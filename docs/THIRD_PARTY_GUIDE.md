# Third-party integration guide

## System memory headroom

Call `APIShared.SystemMemory.TryGetAvailableBytes(out ulong ram, out ulong? commit)`
before optional work with substantial memory requirements. The result is a snapshot
in bytes. It can be queried from any thread, including before game initialization.
The method returns false if available physical memory could not be read. Windows
reports remaining system commit, and native Linux reports it under strict overcommit
accounting. A null commit value means there is no usable limit in the snapshot.
Allow for competing allocations and handle allocation failure. GPU, process-specific
and container limits are separate from these system values.

For a correction that must run before another plugin's Awake, use the bootstrap companion's [early plugin activation observer](DEPENDENCY_BOOTSTRAP.md#early-plugin-activation-observers). Register from your preloader Finish, never ordinary plugin Awake. It observes an existing loader boundary and does not instantiate, reorder or veto plugins.

## Native storage for virtual goods

Use [`ModApiClient.NativeStorage`](NATIVE_STORAGE.md) when custom goods must occupy
native Armory or Granary capacity and trade against real gold. Register before the
first world; issue exchanges only in an authorized engine-protected boundary.
The service owns physical rows, its private ledger and matching save entries.
Recipes, hauling, art, player authorization and command transport remain consumer
responsibilities. Existing overlapping private capacity detours must be migrated.

Follow the [NativeStorage save-policy contract](NATIVE_STORAGE.md#material-save-policy-compatibility-change):
ordinary registrations keep reader 2 and their real-multiplayer path. Explicit
`client.CriticalSaves` enrollment can request the SP/editor writer cohort and
reader 3 before the first storage registration. Follow the
[protected participant workflow](SAVE_DATA.md#opt-in-protected-save-participants).
Legacy import and private-ledger retirement still require a verified consumer migration.

To retire a saved shared good, declare `TryRegisterRetirement` during initialized
startup instead of registering that exact good as active. Its handle returns an
immutable per-building plan and commits the framework drain under the actual
engine monitor in a matching known SP/editor load. Keep private stock passive
until the verified save and restore path can publish it in the current source
generation. For a verified reopened checkpoint, stage and publish the decoded
state through the [retired private restore token](NATIVE_STORAGE.md#restore-private-ownership-from-a-retired-checkpoint).
See the [retirement workflow and retained-history limits](NATIVE_STORAGE.md#retire-one-saved-good).

If retiring an Armory good also moves its stock to an owner-private ledger,
elect the protected owner before the first world. Follow the
[private Armory workflow](NATIVE_STORAGE.md#share-capacity-for-private-armory-stock)
for ordering, world tokens, rack totals and protected checkpoints. Use
`TryBindAndPublishLoadedMap` to select an exact completed map after imports
finish if shared storage has yet to bind. When foreign imports are pending, use
`TryObserveLoadedMapImportCompletion` in the same participant's `Loaded` delivery
before attempting current-world selection.

For a per-building display or withdrawal plan, observe the exact store and call
the registered good's `TryGetQuantity`; combined virtual occupancy is not that
good's quantity. Follow the [protected read workflow](NATIVE_STORAGE.md#read-one-good-in-one-store),
which grants no mutation authority.

For an existing owner ledger, [typed cold import](NATIVE_STORAGE.md#importing-an-existing-owner-ledger)
stages bounded physical allocations and final cargo from the enrolled record's
exact `Prepared` delivery. Commit only after the complete matching load under the
actual engine monitor; all related consumer callers and actor records still need
a lossless migration before the old ledger retires.

Use `NativeStorageClient.TryExchangeBatch` for an authorized lot spanning several
stores; looping single-store exchanges cannot make the lot atomic. Retain the
original snapshots and owner sequence for an in-world retry. See
[batch bounds, capacity and replay](NATIVE_STORAGE.md#atomic-multi-store-exchanges).
This supplies no legacy-ledger import or consumer-save cutover authority.

## External production cargo

Use the existing `NativeStorageClient` cargo methods when an external producer
needs framework-owned undelivered quantity. Register the good, verify production,
create one owner-sequenced lot and save its creation key with the consumer's actor.
After loading, reacquire the lot by key. Use its `Remaining` as authoritative;
there is no second consumer cargo balance to subtract after delivery.

Every call requires an SP/editor world and the caller-held engine monitor. The
consumer proves custody, player authorization and actual arrival; a framework
receipt does not supply that evidence. Deposit uses exact cargo/destination
checkpoints, so retain both original snapshots for the latest in-world retry.
All pre-load snapshots become invalid. Cargo history also adds a qualified save
requirement, including conservative handling of unreadable passive records.
See [the cargo workflow and compatibility contract](NATIVE_STORAGE.md#external-production-cargo) and
[compiled helpers](../examples/ThirdPartyMod/ExternalCargoExample.cs).

## Virtual custom goods

For goods outside the native `eGoods` table, use the caller-owned Content
[`CustomGoodsInventory`](CUSTOM_GOODS.md) for bounded stock, atomic changes,
retry receipts and reservations. Share one authoritative mission instance; the
consumer retains native integration, engine locking, lifecycle and peer authority.
See the [compiled example](../examples/ThirdPartyMod/CustomGoodsExample.cs).

**Contents**

- [Example package requirements](#example-package-requirements)
- [Initialization and ownership](#initialization-and-ownership)
- [Protected native-world observations](#protected-native-world-observations)
- [Namespaces and packaging](#namespaces-and-packaging)
- [Extending APIShared](#extending-apishared)
- [Declaring native hook sites](#declaring-native-hook-sites)
- [APIShared interface language](#apishared-interface-language)
- [Effective native unit moves](UNIT_MOVES.md)
- [Effective world mutations](WORLD_MUTATIONS.md)
- [Native simulation ticks](#native-simulation-ticks)
- [Managed engine-run boundaries](#managed-engine-run-boundaries)
- [Demand-driven engine readback](#demand-driven-engine-readback)
- [Native field knowledge](#native-field-knowledge)
- [Diagnostic opt-in and observer demand](#diagnostic-opt-in-and-observer-demand)
- [Game-independent content](#game-independent-content)
- [Player defeat state](#player-defeat-state)
- [Player views and control](#player-views-and-control)
- [Coop Trail AI start import](#coop-trail-ai-start-import)
- [Mission settings and presets](#mission-settings-and-presets)
- [Optional game-mode permissions](#optional-game-mode-permissions)
- [Multiplayer actions and messages](#multiplayer-actions-and-messages)
- [Script Extender bugfixes](SCRIPT_EXTENDER_FIXES.md)
- [Plugin entry points with optional APIShared](#plugin-entry-points-with-optional-apishared)
- [Versioned save data](#versioned-save-data)
- [Steam game dependencies](#steam-game-dependencies)
- [Workshop package cleanup](#workshop-package-cleanup)
- [Loose Workshop packages](#loose-workshop-packages)
- [HUD integration](#hud-integration)
- [Sharing action and HUD hooks](#sharing-action-and-hud-hooks)
- [Sharing native market price queries](#sharing-native-market-price-queries)
- [Staged values and health](#staged-values-and-health)
- [Ordering units taken from AI groups](#ordering-units-taken-from-ai-groups)
- [Reacting to created and recruited units](#reacting-to-created-and-recruited-units)
- [AI military admission](AI_MILITARY.md)
- [Assassin obstacle completion](#assassin-obstacle-completion)
- [Weighted Assassin reconstruction](#weighted-assassin-reconstruction)
- [Gate access contributions](#gate-access-contributions)
- [Enemy-unit building proximity and Peace Time](#enemy-unit-building-proximity-and-peace-time)
- [Plague standing-height policies](#plague-standing-height-policies)
- [Rounded fear popularity](#rounded-fear-popularity)
- [Situational sound rules](#situational-sound-rules)
- [General in-game tooltip extensions](#general-in-game-tooltip-extensions)
- [Building tooltip text](#building-tooltip-text)
- [Multiplayer map lookup and lobby system hints](#multiplayer-map-lookup-and-lobby-system-hints)
- [End-screen presentation](#end-screen-presentation)
- [Shared render and pause-menu presentation](#shared-render-and-pause-menu-presentation)
- [Mapper selection camera](#mapper-selection-camera)
- [Lord statistic columns](#lord-statistic-columns)
- [Packaged Lord presentation](#packaged-lord-presentation)
- [Lord message replacement](#lord-message-replacement)

## Example package requirements

The [third-party plugin example](../examples/ThirdPartyMod/ExamplePlugin.cs) declares
its required APIShared and Script Extender minimum versions in its BepInEx attributes
and [info.json](../examples/ThirdPartyMod/info.json). Keep these declarations consistent
in your own mod, choosing minimum versions for the APIs it actually uses. The complete
example uses more APIs than the networking example alone; check their individual requirements.
Install the complete APIShared package and reference its assemblies with
`Private=false`. The example references both `APIShared.dll` and
`APIShared.Content.dll`; neither is bundled in the consumer. Its GUID is
`Example.Author.APISharedDemo`, independent of ExtendedData and the modpack.

## Initialization and ownership

Use your plugin's stable GUID for `ApiShared.ForMod`. Keep the resulting client, logger, settings and callbacks in a static runtime or a long-lived publisher. Register managed lifecycle services from `Awake`, after the hard APIShared dependency has initialized. Acquire native services in `WhenReady`. Never treat a native failure as proof that all managed services failed. `WhenReady` is a terminal global-state notification, not a Unity-thread dispatcher: late callbacks run synchronously on the registering thread, early callbacks on the initialization publisher thread. Call Unity/Noesis operations only from a known Unity-thread entry point.

The example library compiles against ordinary public assemblies and has no `InternalsVisibleTo` access. Build it with the game path supplied through `GameDir`; its APIShared reference defaults to this repository's output for verification and can be overridden with `ApiSharedDir` for normal installed use. APIShared's build driver compiles it as a consumer check, but does not install it into the game.

## Current-mission PlayState readiness

`ModApiClient.TryGetMissionPlayStateReadiness` supplies the additive
`IMissionPlayStateReadinessCapability`. Managed lifecycle Start does not imply that
Vanilla has published a current-mission `GameData.lastGameState`: multiplayer may
still wait for peers, and presentation can be paused. Register a stable owner-local
ID through `TryRegisterObserver(id, onReady, out diagnostic)` on Unity. Keep the
capability and callback for the process lifetime. Already-ready registration may
replay synchronously before returning; otherwise delivery occurs on Unity when a
fresh current-mission PlayState is observed. There is no loading-duration deadline.

`MissionPlayStateReadyNotification` contains immutable `Context` and `IsReplay`.
`Current` is safe to query from any thread and returns the ready current context,
or null while waiting/outside a mission. End and replacement invalidate it. Before
performing deferred work, require `capability.Current?.SessionId` to equal the
receipt's session. Callbacks are exception-isolated and cannot revive an ended
session. Registrations made inside a callback receive their replay after it exits.

Readiness tracks managed Start plus a nonnull PlayState reference different from
the earliest pre-initialization reference. It reuses lifecycle, GuiChecks and the
existing Unity work publisher; GuiChecks completion alone is not readiness. This
does not authorize gameplay or establish HUD roots, a player identity, converged
roster, selected report viewpoint or fresh report values after switching views.
Keep those feature-specific checks. Existing lifecycle Start behavior is unchanged.
The compiled [example](../examples/ThirdPartyMod/MissionReadinessExample.cs) shows
registration and session validation.

## Deferred Unity work and refresh demand

Requires APIShared 0.26.0 or later.

`ApiShared.ForMod(yourGuid).Ui` provides presentation work independently of native
or network readiness. `TryPost(Action)` always defers through the existing validated
Unity synchronization context, even on Unity. FIFO means enqueue order; a nested
post may run in the same drain. It is not a next-frame or render-phase promise.
False means unavailable; accepted work is not durable across context failure or
shutdown. `Network.TryPostPresentation` retains its existing contract and queue.

Register a stable owner-local ID with `TryRegisterBeforeRender(id, callback, out
registration, out reason, order)`. Registrations are process-lived and initially
dormant. Handles are thread-safe: `Request()` coalesces refreshes; `RequestAfter(delay)`
keeps the earliest nonnegative monotonic deadline, and zero is immediate. An immediate
request satisfies an older deferred refresh. Invalid/overflowing delays throw before
changing demand. Delays run on the first rendered frame at/after the deadline,
including while paused, without catch-up calls. They are refresh requests, not action timers.

`SetContinuous(true)` requests every rendered frame; false preserves separately
pending work. `CancelPending()` clears uncaptured immediate/deferred work, leaving
continuous demand unchanged. Each callback runs at most once per rendered frame.
The service freezes a pass and consumes current requests before invoking callbacks;
requests or toggles during it apply to later frames. A canceled frozen callback may
still run once. Keep current session/HUD guards and never permanently capture a map's
view. Callbacks and diagnostic failures are isolated, outside registry locks.

Ordering is `order`, ordinal owner GUID, then ordinal registration ID. No ordering
against foreign Unity callbacks or Vanilla GUI writes is promised. Use the existing
`PresentationEvents.GuiChecks` for post-Vanilla HUD writes, concrete input events for
input, and simulation events for gameplay. Do not throttle commands, authorization,
input protection or decisive save/load checks. Use bounded delays only for presentation
whose latency permits them. See the compiled [example](../examples/ThirdPartyMod/UiWorkExample.cs).

One static publisher survives startup cleanup. Dormant, waiting and steady continuous
scheduler paths allocate nothing after warm-up; real demand changes may allocate
copy-on-write snapshots. Callback cost and application-level scans remain the consumer's
responsibility. Internal lobby fallback remains 15 rendered frames; save preparation
continues every frame only while pending and not already loading.

## In-game test automation

For a batch test with its own Unity Update driver, call
`client.Automation.StartManual(runId, steps, logger, completed)` on Unity and
retain the returned run. In the existing driver, call `run.AdvanceFrame()` from
`Update` and clear the reference when it returns false. Both modes share one
active run per process. Manual advancement checks pending mission PlayState
readiness and advances at most once per Unity frame. Readiness observers use
their ordinary Unity delivery and can run before the manual test step.

Continue advancing after `Cancel()` so iterator cleanup can run. With
`quitWhenDone: true`, continue advancing after the completion callback until
the log flush and quit request are issued. Use render-driven `Start` for
render-phase work. Draw or screenshot assertions still require a rendered
game view.

Use the four-required-argument overload
`StartSkirmish(map, opponents, peaceTimeMinutes, beforeLaunch)` for deterministic
consumer preparation after the SDK has selected the map, added opponents and
applied optional lobby peace time. The synchronous Unity callback runs once,
then the SDK revalidates the exact live room and selected map before ordinary
Play. Throwing aborts launch. Keep it short; do not yield, start another mission
or retain transient native pointers. The existing three-argument overload keeps
its optional peace argument and delegates with no callback. In particular, a
third `null` remains unambiguous and argument validation stays deferred until
enumeration. Do not interleave preparation with unspecified iterator yields:
old frontend lobby objects may remain visible before the SDK opens a new room.

To watch AI lords without a human player, use the five-argument overload
`StartSkirmish(map, opponents, peaceTimeMinutes, beforeLaunch, spectator: true)`.
It follows the game's own order: once the lobby shows its human player row the SDK
presses Vanilla's "EnableSpectatorMode" lobby option, which removes the human row
and sets the spectator flag, and only then selects the map and adds the opponents.
The step fails with a reason when the option throws, a human row remains or the
flag is not set. If the lobby then offers no peace time, the failure names
spectator mode as a possible cause. All later
lobby checks, including the final revalidation before Play, expect the same room
with no human row and the flag still set. After the managed start the step waits
for the first fresh PlayState and fails unless the engine reports spectator mode.
The resulting mission is an ordinary local Skirmish; do not rely on a local player
ID in it. With `spectator: false` the overload is identical to the four-argument one;
the existing overloads are unchanged.

Use `StartSkirmish(SkirmishStartOptions)` for a reproducible local lobby.
The map is a unique basename or a full path. The opponent list contains one
`SkirmishAiSlot` per AI, in addition order. An AI slot can identify a built-in
lord by enum or an installed custom lord by exact catalog name.

```csharp
var options = new SkirmishStartOptions("test AI.map", new[]
{
    new SkirmishAiSlot(AILords.SK_SALADIN)
    {
        Placement = new SkirmishSlotPlacement(startPosition: 1, team: 2),
        Aivs = new[] { new SkirmishAiv(variant: 1) },
        AivRotationDegrees = 0
    }
})
{
    Human = new SkirmishSlotPlacement(startPosition: 0, team: 1),
    PeaceTimeMinutes = 0,
    GameSpeed = 40,
    StartingGoods = SkirmishStartingGoods.Medium,
    PrebuiltCastles = false,
    AutoTrade = false,
    AutosaveMinutes = 0
};
foreach (var wait in run.StartSkirmish(options)) yield return wait;
```

Start positions are the map's authored zero-based keep slots. Use the same
one-based team number for allies. Omitted positions use unclaimed starts.
Spectator mode takes two or more AI players and omits the human placement.
An omitted rule keeps its current lobby value. An explicit peace time
uses the local engine setup even when the game hides the peace time control.
Enabling prebuilt castles requires advanced Skirmish rules to be enabled in the lobby.
Set `ExtremeTroops` to select or clear the stock Extreme Troops rule. An omitted
value keeps the lobby's setting. Automation verifies an explicit value after
`BeforeLaunch` and before Play. The mission's effective capacity still depends
on the engine and map. Measure the running mission when capacity matters.

To specify an AIV, pass a shipped variant (one-based within its Default,
Community or Historical set) or the exact catalog name or absolute
`.aivjson` path. A single selected design pins the variant. An exact
rotation of 0, 90, 180 or 270 degrees also requires a single design.
With multiple designs Vanilla's fit selector chooses among the supplied
candidates in the initial match. Vanilla may retain only the first design in
serialized restart data. Set `Aic` to an exact catalog name or absolute
`.lordjson` path to override that slot's AI configuration independently.
These paths must already be indexed under the selected lord by the game.
Missing or ambiguous assets cause a failure before Play. AIV fit and the
resulting simulation state can be checked in subsequent automation steps.

`AutomationRun.StartSkirmish` accepts the native `AILords` enum (Rat is1),
and translates it to Vanilla's distinct zero-based lobby type (Rat is0) for
both adding and confirming opponents. Earlier builds passed the native value
directly and therefore selected the next lord. This corrects that behavior
without changing the public signature or accepted enum range; callers must not
compensate by passing a different enum member. It does not bypass DLC eligibility.

Get the owner-bound client with `ApiShared.ForMod(yourGuid).Automation`. After
APIShared initialization, explicitly start a run on Unity from your development
build. A run receives a GUID, a sequence of named `AutomationStep` objects and a
BepInEx logger. It emits one terminal `INGAME_TEST run=… result=…` line and can
optionally quit the game. The caller owns scenario selection, activation and
restoration of external settings and files.

Steps yield `AutomationWait.NextFrame`, `Delay` or `Until`, and may throw to
fail with context. Each step has a monotonic deadline, including during pause.
Keep callbacks short. An individual synchronous game call cannot be preempted
by a frame-based timeout. Use unbound steps to load a local save or start local
Skirmish, and mission-bound steps for the subsequent assertions. Wait separately
for fresh PlayState and native tick progress. Capture the current mission before
using a mission-scoped action. Quitting is explicit and applies after success,
failure or cancellation.

Use the Extender directly for unit and wall creation inside `InSimulation`.
Return managed values from that scope and keep native pointers inside it.
`TrySpawnBuilding` confirms an ordinary single-building placement through the
existing Extender event. Supply the audited sprite variant for the chosen mapper.
Noesis clicks send input through the active game view. Verify the outcome as a
separate assertion. The helpers target local tests and leave lobby and mission
settings policy to the regular game and APIShared entry points.

To check graphics, call `TryGetDrawnTileSprite(gameX, gameY, out info, out reason)`
or `TryGetDrawnUnitSprite(unitId, out info, out reason)` from a step. Both are
read-only, Unity-thread only, need a current mission and never throw: outside
the map, off the Unity thread, without a mission or when nothing is drawn they
return false with a reason. The tile query converts the game tile with the game's
own conversion for the current view rotation and reads the sprite from that
cell's tilemap as Unity last refreshed it, so yield a frame after changing the
world or the view. The default layer is the tile image; pass
`DrawnSpriteLayer.Chevron` for the cell's raised-edge overlay. A tile without a
building reports its ground sprite. The unit query reads the game's body renderer
for that unit ID, which exists only while the unit is in the drawn area of the map;
flags, health bars and other attached renderers are not reported.

`DrawnSpriteInfo.IsVanilla` is true only when the drawn sprite is one of the game's
own sprite objects, as it loaded them from its resources, and that object sits in a
slot of a sprite file (GM) table, primary or alternate frame. Then `File` and
`Image` give the GM number and zero-based table slot. If the sprite appears in several
slots, the helper reports the first match, looking in the primary table before the
alternate table. Paint callbacks can receive a different, requested image number.
For other sprites, both values are -1. Art appended to the game's tables or swapped
into existing slots by other mods (including Script Extender sprite and atlas overrides) is not
Vanilla, even when it reuses the Vanilla sprite name, file and image number: the
GM tables alone cannot tell, because such mods extend or overwrite them while the
game loads. APIShared therefore reloads the game's own sprite resources once and
caches them; the first query after loading is slower. Compare `SpriteName` and
`TextureName` to recognize your own art. Non-Vanilla does not necessarily mean
mod art: the game's own sprites outside its GM tables, such as the open-tile
fallback ("XXXSH1 Big Tile"), "Debug Logic" images and debug tile overlays, also
report `IsVanilla` false. Each query scans the game's sprite tables once, so avoid
calling it every frame.

Verified in game (build 24816905): the unit query's keys are the Script Extender
unit IDs; tile queries on visible tiles work; art another mod appended to a GM table
reports `IsVanilla` false while the game's own art in the same table reports true;
the spectator Skirmish start works; and a 3840x2160 screenshot is a PNG of about
17 MB, so keep screenshot runs short. Not verified in game: the compiled example
below, the `Chevron` layer, rotated views (only the North view was tested) and
overrides swapped into existing slots (covered by stand-in tests only).

`TryCaptureScreenshot(path, out reason)` asks Unity for a PNG of the game window.
It does not change the game or simulation; it writes only a removed probe file and
the screenshot. The path must be fully qualified, end in `.png`, lie in an existing
directory that accepts a test write and must not exist yet; device and
extended-length forms (`\\.\`, `\\?\`) are refused and no directory is created.
APIShared never overwrites an existing file, but Unity writes at the end of the
frame: a file that someone else creates at that path within that frame may be
overwritten, so use a path only your run writes. False with a reason replaces exceptions. True only means
that Unity accepted the request: Unity writes the file asynchronously at the end of
the frame and reports no later failure. Wait in the step before using the file:

```csharp
if (!run.TryCaptureScreenshot(path, out string reason)) throw new InvalidOperationException(reason);
yield return AutomationWait.Until("screenshot " + path, () => File.Exists(path));
yield return AutomationWait.NextFrame;
```

The step deadline bounds this wait. A minimized or hidden game window may produce
no file. APIShared does not compare images.

The compiled [example](../examples/ThirdPartyMod/AutomationExample.cs) shows both helpers
in an opt-in run (config entry `Automation.RunSpriteProbeExample`, off by default):
after the player starts a local mission (it stops with a log note in real
multiplayer, the tutorial or the map editor) it waits for PlayState and the closed
briefing, finds the origin tile of the local player's keep inside `InSimulation`,
logs the tile sprite drawn in that cell and saves a screenshot under
`BepInEx/APISharedExample/screenshots`. That cell sprite is not necessarily "the
building's image": which cell of a multi-tile building carries which image (a
building part, ground or nothing) is decided by the game. Where another mod, for
example a lord graphics package, has replaced the image in that cell, the same
query reports `IsVanilla` false.

## Namespaces and packaging

Use `APIShared.ModSettings` for settings and `APIShared.GameModes` for mode contracts. Settings XAML imports `clr-namespace:APIShared.ModSettings;assembly=APIShared`. Compile against the selected APIShared package and check that it contains every API used by your mod; this guide describes the source checkout. Author-specific permission tables belong in consumers, rather than APIShared; construct profiles for your own rules. Command/formation implementations belong to their consuming mods; use the public route-search events for the documented preference extension.

Release consumers with hard minimum APIShared/Script Extender versions and `<Private>false</Private>` for runtime references. Never include APIShared.dll, Script Extender DLLs or game DLLs in the consumer package. Put your XAML under the usual mod Override directory. Keep one centrally installed APIShared instance.

For a settings upgrade that derives a new property from older stored values, implement
`IModSettingsStoredSnapshotMigration`. It receives sparse selected values before defaults;
explicit empty/null/default values still count as present. The existing mission converter
remains separate. Custom readers use `ModSettingsMigration.MigrateRawStoredSnapshot` at
that same boundary; see [the stored-value conversion contract](MOD_SETTINGS.md#converting-missing-stored-values-before-defaults).

## Extending APIShared

When extracting settings into another plugin, declare an owner move through
`ModSettingsMigration.RegisterModMove` before mission preparation. Reuse the existing
renames/converters for property-level changes. Explicit destination data remains
authoritative, and Player author rules follow the new owner. Custom Map/Trail readers
must migrate their detached author document before provider checks and reset-source
caching; see [the migration contract](MOD_SETTINGS.md#moving-mission-settings-between-mods).

Use the [catalog source map](API_CATALOG.md#source-map) to find the current contract
and its implementation. The [architecture guide](../ARCHITECTURE.md#finding-and-extending-a-feature)
explains where shared behavior, hook ownership and consumer algorithms belong.
Follow [CONTRIBUTING](../CONTRIBUTING.md) for setup and tests. An ordinary clone of
this repository is sufficient; no maintainer workspace or AI assistant is required.

## Declaring native hook sites

Prefer a shared APIShared service; use the registry for hooks APIShared doesn't cover
yet. Where a service exists (for example market price queries), subscribe to it instead
of hooking. If your mod detours, patches or validates bytes of CrusaderDE.dll that no
service covers, register those spans in `APIShared.NativeSites.NativeSiteRegistry` from
your `LibraryLoaded` handler before installing anything, and keep Vanilla behavior when
the result is a refusal. A refusal identifies the conflict; it does not resolve it. If
another mod really needs the same point, propose a shared service with ordering, veto
and replacement rules. An accepted overlap is not a compatibility guarantee. Modes,
overlap rules, when to use which, and limits: [Native sites](NATIVE_SITES.md); workflow:
[compiled example](../examples/ThirdPartyMod/NativeSiteExample.cs).

## Safe managed IL patches

MonoMod rebuilds a method from its original IL whenever any IL hook or Harmony
patch of it changes, and runs every applied manipulator and transpiler again. A
manipulator that throws there drops every IL edit and Harmony patch of that
method, including other mods' patches, and keeps failing every later change
because it stays applied. Edits that expect the IL of a game version or of
other hooks are exactly the ones that can throw after an update.

- **IL hooks:** install with `SafeIlHook.TryInstall(ownerGuid, id, method,
  manipulator, log, out hook, out reason)`. It validates the edit on a copy
  (including code generation and JIT), applies it permanently, and on every later
  rebuild catches any exception and restores the body it received. Nothing is
  installed when it returns false. `IsApplied`, `Diagnostic` and the `Rebuilt`
  event report the latest rebuild. A presentation feature may follow them; keep
  gameplay or multiplayer-relevant readiness fixed after installation, so a
  later rollback never flips it mid-mission. The `id` is passed to MonoMod unchanged.
- **Own installers:** `SafeIlHook.Wrap(...)` returns the guard and its
  non-throwing `Manipulator` for an `ILHook` you create (with `ManualApply`);
  validate with your raw manipulator, which may throw.
- **Independent parts:** `SafeIlHook.TryEdit(il, edit, out error)` rolls back
  one part of a manipulator and keeps the rest.
- **Harmony transpilers:** return
  `SafeTranspiler.Run(ownerGuid, id, instructions, transform, log, outcome)`.
  The edit runs on copies and is fully evaluated; on an exception the original
  instructions are returned. Validate the original IL before patching, for
  example with `PatchProcessor.GetOriginalInstructions`, so an unsupported game
  version fails the installation instead of leaving the method unchanged.

Find all sites before the first edit. These helpers cannot repair IL that is
accepted but later rejected by code generation, nor another mod's throwing
manipulator.

## APIShared interface language

APIShared's own UI uses `Locales/<locale>.txt`, not consumer/modpack resources.
The internal reader is not a public localization service. Files are UTF-8 with
`Key=Value` entries, `#` comments, named `{Placeholders}`, `\n` for line breaks and
`\\` for a literal backslash. Values retain spaces and may contain `=`.
English and German are maintained; other supported game catalogs currently contain
the same keys with English substitutes. Duplicate/unknown keys, invalid UTF-8 and
changed placeholder sets reject that external catalog with a diagnostic.

In game, an explicit Extender language override wins, followed by Steam's game
language, the Extender fallback and English. Main-thread UI calls publish the
selected language for workers; catalogs are cached per language. Missing keys use
English. The English file is also embedded in the assembly, so missing or damaged
installed catalogs retain usable messages. The publisher uses the operating
system's UI culture; its reader and English resource are compiled into the tool.
Generated warning bootstraps compile their own reader, language selector and
catalog resources and work before APIShared is installed. Launcher helpers read
catalog data without executing it. Package/build evidence includes the catalogs.

For preset consumers, continue overriding
`ResolveSettingsUiText(string key, string fallback)` if needed. Existing `Common.*`
keys and their English fallback values are retained; a nonempty consumer result
that differs from the key takes precedence. Empty/key results or translation
exceptions fall back to APIShared's selected catalog. APIShared does not replace
Vanilla text or text supplied by consumers. Technical diagnostics, protocol values
and mod identities are not translated.

## Protected native-world observations

Acquire `ModApiClient.TryGetNativeWorldReads` after API publication when a read
needs the existing mission owner's coherent loaded-world and managed-ready
metadata. Call under the acquired client's exact engine monitor. The overload
taking a retained snapshot checks opaque world identity and returns fresh mode
facts; old snapshots remain historical values. Queued lifecycle events and a
cached mode decision cannot substitute for this read.

This is point-in-time observation, including known multiplayer, with no mutation,
transport, native pointer lifetime or synchronous before-reset authority. Follow
the [mission observation guide](MISSION_LIFECYCLE.md) for acquisition, readiness,
refresh, failure and native ownership limits, and the
[compiled example](../examples/ThirdPartyMod/MissionExample.cs).

## Native simulation ticks

Requires APIShared 0.22.0 or later (`SimulationClock`: 0.23.0 or later).

For synchronous initialization work, use the existing mission lifecycle phases.
`Simulation.SimulationClock.TryGetCurrentTick(expectedMission, out int mapTick)`
is available after successful native loading, before managed readiness is required.
The internal gate is updated before `NativeLoaded` observers run and cleared before
another native load/unload or mission retirement. The expected mission must still
be active; a read rechecks the immutable load token to reject same-attempt reload
races. Before native completion there is no substitute clock. This helper does not
make a callback safe for arbitrary mutations, acquire the engine lock, or add an
initialization tick event. Existing initialization notifications do not replay.

Use `Simulation.SimulationClock.TryGetElapsedTicks(startTick, currentTick, out elapsed)`
only for values from the same mission. It supports signed wrap and distances up to
Int32.MaxValue; backwards/ambiguous distances return false. Keep availability in
separate state: zero, negative ticks and Int32.MinValue are valid native values.
Early synchronous transactions should use their operation scope until map time is
available, rather than borrowing the preceding mission's counter.

After APIShared's library initialization, register once with
`Simulation.SimulationTickEvents.TryRegister(ownerGuid, registrationId, callback, out reason, order: 0)`.
Failure returns a reason; keep the dependent feature inactive. Registrations last
until process exit. Use logical activation in the callback rather than registering
again at each map start. Callbacks run synchronously on the simulation publisher's
thread, outside registry locks, ordered by order, ordinal owner GUID and registration
ID. Exceptions are isolated per registration; registrations added during delivery
start at the next tick. There is no replay, catch-up or main-thread dispatch.

The argument is the signed Int32 representation of the native map counter, preserved
in saves. Duplicate/older ticks in the same mission and reentrant publications are
suppressed, including across Int32 wraparound. A new mission may reuse earlier tick
values. `TryGetCurrentTick(out int mapTick)` reads the same source without activating
notifications. Check its Boolean result: zero is valid and is not an unavailable
sentinel. Read in the simulation context or at completed mission initialization
while simulation is stopped/locked; the getter acquires no engine lock.

Only fully started missions publish, including the editor. Pending or failed loads,
menus and unavailable native time sources publish nothing. The service uses the
central mission lifecycle and the public Extender `GetElapsedMapTicks` getter.
It forwards the existing Extender time callback and reads the native counter once
for all APIShared recipients of that publication. Paused/skipped simulation steps
do not advance the native counter. Delivery still depends on the Extender reaching
its event: an exception in earlier Extender triggers, runners or subscribers may
prevent a notification. This adapter cannot recover that lost callback.

**Multiplayer:** the audited Extender `GameTimeManagerAPI.OnTick` argument comes
from `Director.getSimTickCount`, a local engine-run counter that includes multiplayer
frame skips and FPS compensation. Do not use that argument to schedule tick-dependent
multiplayer mutations. The callback context itself is suitable; this API provides
the native map tick without changing existing Extender events, R3 schedulers,
timestamps, high-precision clocks or timer serialization. Register matching callbacks
before the mission on all peers, use synchronized settings and deterministic state,
and keep game mutations synchronous. Do not block, touch Unity/Noesis, or modify
native scenario/timeline vectors from these callbacks.

For a periodic rule, capture the current map tick at completed mission start and
on logical reactivation; execute only later matching boundaries. This preserves
save phase and avoids repeating the boundary already present in the loaded save.
Feature permission, recipient selection and accounting remain the consumer's job.

## Attack target rules

Register one or more owner-local rule sets with `Units.AttackTargetRules.TryRegister`
during startup (APIShared 0.43.0+). Check `IsAvailable` after native publication.
Each endpoint can match a native controlling player (including neutral zero),
unit type, a world-specific global ID, or their conjunction. Null matches any.
Rules are directed unless bidirectional is selected. All owners contribute
exclusions, so an earlier match cannot be overridden by another owner.

Initial configuration uses `TrySetConfiguredRules` with identical agreed
settings on all multiplayer peers. It supports a condition on the actual
native Peace Time flag, including its exact expiration. For world-specific
rules use `TryReplaceRules` with the current mission and an increasing revision.
In real multiplayer, call it from an authenticated Chore receiver after
authorizing the native issuer and requested mutation. The receiver applies
the agreed state on all peers at the execution tick. UI, ordinary ticks and
Steam deliveries cannot directly publish world-specific multiplayer rules.
Republish agreed rules for the restored world after a load.

The hook covers the audited melee contact, candidate and ranged revalidation
paths reaching the native pair predicate. It does not cover all attack orders,
damage sources or the Hunter bypass. A nonmatch preserves the original result.
This API does not negotiate treaties or synchronize consumer settings itself.

## Troop-command observation

Register with `Units.TroopCommandInputEvents.TryRegister` after managed
initialization (APIShared 0.44.0+). The observer receives the final local map
tile and an immutable list of unit IDs in cursor order. Slots filtered out
by the Extender are omitted. The observer runs synchronously
under the existing engine monitor before Vanilla processes the tick.
The Extender's selection replacement gestures do not produce a notification.
The release can represent a move or another action, and Vanilla can still
reject it. Treat it as local input only. Keep gameplay policy and multiplayer
authority in the consumer.

## Managed save observation

Register with `Savegames.ManagedSaveEvents.TryRegister` during startup
(APIShared 0.42.0+). Begin receives immutable call arguments and can return
state for its own completion callback. Both callbacks run on the caller thread
using the same ordered registration snapshot. A nested call has its own state.
Callbacks must return promptly and avoid invoking saves or touching the UI.

Each invocation publishes completion once, even if Harmony re-enters the
finalizer. Completion reports the boolean seen at the finalizer, a skipped original,
or an exception. A skipped or throwing invocation has no result. The path
seen at completion can differ from the initial path when another patch
rewrites it. These observations neither authorize mutations nor prove that the
file reached disk. The observer also sees map exports through the managed
entry point. Native synchronized saves that bypass it have their own contract.

## Managed engine-run boundaries

After APIShared managed initialization, register a paired observer with
`Simulation.EngineRunEvents.TryRegister(ownerGuid, registrationId, begin, end, out reason, order: 0)`.
Both callbacks are required. Use a stable mod GUID and an owner-local registration
ID. If the shared boundary is unavailable, registration fails with a reason.
Registrations last until process exit. Keep transient scope state in the consumer.

Each call admitted to the existing managed engine-run wrapper takes one
registration snapshot. Begin and end both run in ascending order, then by
ordinal owner GUID and registration ID. They run synchronously on the engine
caller's thread. A registration added during a callback participates in the next
snapshot. A nested admitted engine call takes its own snapshot and completes its
pair before returning to the enclosing call.

End runs after a zero result, a failed begin callback, or an exception in the
original. Callback failures are isolated. The original result or exception
reaches the caller, and calls rejected by engine admission emit no callbacks.
There is no replay, veto, replacement or dispatch. Keep callbacks short and
avoid touching Unity/Noesis, blocking, or initiating another engine run. The
pair identifies a managed engine call. Use native ticks to observe advancement
and a feature-specific readback to establish gameplay effects.

The shared owner has an [internal NativeRun exclusion foundation](WORKER_PRODUCTION_BONUS.md#internal-nativerun-exclusion)
for independently qualified APIShared integrations. It is not a public suspension
or veto service. A rejected or stale queued call emits no pair and has no replay,
including a queued call crossing a suspension epoch after its final hold releases.
The mechanism excludes only the covered managed run/preDLL chain; Director counters,
Timer/multiplayer processing, load/reset paths and foreign native calls are not paused.

## Demand-driven engine readback

After APIShared native initialization, call
`Statistics.EngineReadbacks.TryRegister(ownerGuid, stableId, copyPreparedRawData, out registration, out reason)`.
Registration is permanent and rejects duplicate owner/ID pairs; `reason` names the
unavailable publisher, missing argument or duplicate. The overload without `reason`
has the same behavior. On the main thread,
prepare private reusable buffers and immutable request identity, then call `Request()`.
The existing `EngineInterface.run` / `MemoryBuffers.returnBuffer` publisher invokes
requested readers in ordinal owner/ID order, after native execution and managed
state copying but before the completed buffer is published. It additionally verifies
current-thread ownership of `EngineInterface.threadLock`. Runs without a completed
buffer retain demand. This is not proof that game time advanced.

The callback may only copy bounded raw data into that request's prepared storage.
Do not allocate, wait, log, call providers or touch Unity/Noesis/view models there.
Publish completion atomically and consume it on the main thread. Keep a running
buffer owned until completion; `Cancel()` drops queued demand but cannot interrupt
an already executing callback. Recheck mission, HUD generation and information
rights before publishing. Clear sensitive retired data after producer ownership
ends. Never retain game-native pointers between callbacks.

For example, prepare a buffer and set an atomic queued state on the main thread;
let the registered callback claim that state once, copy native fields and release
publish a completed state in `finally`. A main-thread zero-wait `Monitor.TryEnter`
fallback may claim the same job while paused. Consume a completed state from an
existing GUI publisher; avoid per-request dispatcher closures under the engine lock.
Requests during a callback are retained for a later publication. Callback exceptions
are isolated; use `TryTakeError(out error)` outside the critical section. The broker
provides no refresh cadence, session validation, automatic retries or coherent UI
snapshot: those are consumer responsibilities. Dormant registrations do no copying.

## Native field knowledge

Use `APIShared.NativeKnowledge.NativeFieldCatalog.Default` for offline metadata and
`NativeFieldReader.TryGetCurrent(out var reader)` after native initialization for
the actual process image. Retry acquisition from an existing appropriate publisher
if called too early; no Unity component or new polling loop is needed. A reader for
an unknown image reports `UnsupportedImage` on reads. Catalog field IDs remain stable
through name improvements; meanings and storage verification are independent.
Callers own native pointer validity, the game-thread/lifetime contract and correct
view origins. See the [complete usage contract and example](../src/NativeKnowledge/INTEGRATION.md)
and [field/evidence reference](../src/NativeKnowledge/FELDKATALOG.md).

For reverse engineering, see the separate [function-name reference](../src/NativeKnowledge/FUNKTIONEN.md).
Its hash-bound authoring JSON is not consumed by the runtime and grants no native-call contract.

## Diagnostic opt-in and observer demand

Search `API_SHARED_DIAGNOSTICS` in the sources to find optional tracing and its
activation boundaries. APIShared's local `BepInEx/config/APIShared_Serp.cfg` has
`[Diagnostics] Enabled = false` by default. Set it to `true` and restart the game
to enable Debug messages; Debug output additionally requires a BepInEx listener
that accepts Debug. Changing the config during a session does not change this
startup snapshot. APIShared logs a warning on every start with the persisted switch
enabled. Neither the branch nor Debug/Release compilation enables tracing implicitly.

Info messages are not gated: APIShared keeps their number small at the call sites
(one-time startup and state markers such as Workshop installation outcomes), so they
are available in every player log. Routine and per-use tracing is Debug. Scroll
tracing additionally needs the caller's `enableScrollDiagnostics` option. Services
receive a forwarding logger so their direct Debug calls cannot bypass the gate.
Successful native-site summaries are not constructed without opt-in; refused
registrations still produce warnings. Warnings, errors, capability failure results
and recovery evidence remain available.
Workshop installations performed by the preloader at game start are logged on the
BepInEx source `APIShared.WorkshopInstall` without opt-in; the plugin reports their
outcome once from `_APIShared/I/result.txt`. The independent dependency bootstrap
otherwise emits only warnings/errors and creates no tracing files.

Consumer observation contracts retain their existing behavior: registering an
`IAivBuildStepObserver`, `IEnemyBridgePathObserver` or temporary gate-route observer
is explicit demand for those callbacks, not automatic APIShared tracing. Without
registration these paths do not gather observer payloads. The owner of a temporary
gate-route observer can also use `SetObservationEnabled`. Consumers must apply
their own explicit diagnostic switch before registering diagnostic observers and
before doing diagnostic analysis. APIShared's log switch does not suppress their
callbacks, failure notifications, gameplay events or public query results.

The switch also affects Debug messages written through consumer-provided loggers.
Public signatures, observer registration, callback ordering/lifetime and gameplay
behavior are unchanged. For troubleshooting, enable both APIShared's switch and any
relevant consumer/page switch.

The release driver prints an advisory summary from the staged DLL/configuration.
A compiled enabled default or shipped `Enabled=true` produces a prominent warning;
an unknown diagnostic state is reported as unknown. These notices never reject a
release. Diagnostic builds may deliberately be published. Local user configuration
can override the package default and is not inferred from a release summary.

## Game-independent content

For JSON documents keyed by mod GUID, reference `APIShared.Content.dll` (target:
.NET Standard 2.0). Runtime mods use `Private=false`, declare the APIShared plugin
dependency, and install the complete central package. Do not bundle an additional
Content DLL with a consumer. Offline tools may deploy this game-independent library
with their own executable; they do not need APIShared.dll or the game.

Call `APIShared.ModData.ModDataNamespaceReader.Read(json, modGuid, source)`.
The result exposes `Status`, `Success`, canonical `ModGuid`, caller-supplied `Source`,
`Data`, normalized `Json` and `Diagnostic`. Data and nested objects/arrays are read-only
independent snapshots. GUID matching ignores case; duplicate GUID casing, blank keys
and non-object namespaces invalidate the entire document, including unrequested entries.
Missing namespaces and invalid requests have separate statuses. BOM text is accepted;
the underlying parser limits JSON nesting to 64 levels. There is no generic byte limit:
source-specific limits and authoritative host selection remain the caller's responsibility.
The parser does not read files or apply gameplay settings.

ExtendedData exposes its result types from ExtendedData.Core.dll through adapters
to this implementation. Its Lord sidecar/snapshot limits and host-data rules apply.

For bounded sidecars, `ModDataDocumentJson` centralizes document/namespace limits
and strict caller-owned stream decoding. Runtime `ModDataAccess` reads current map
data or explicitly local Lord sidecars independently of ExtendedData, and exposes
an optional confirmed selected-Lord provider. See [mod data access](MOD_DATA.md)
for provenance, lifecycle and provider contracts; a local read is not host confirmation.

For schema-3 mission settings, use `APIShared.ModSettings.MissionModSettingsDocument`,
`MissionModSettingsEntry` and `MissionModSettingsJson` from the same Content assembly.
The codec parses JSON text or a decoded dictionary (`ParseDocument`), validates and
serializes deterministic CRLF JSON. Text parsing and serialization enforce 8 MiB
of UTF-8; decoded-object callers own the enclosing document size limit. Each mod
can supply up to 16384 combined player names and fixed overrides, counted before
deduplication. Values are Boolean/string/integer/decimal/double scalars or flat
scalar sequences; null, float, objects and nested sequences are rejected.

These are mutable authoring documents. Missing mods/settings use mod-defined
defaults; `PlayerSettings` selects player values and `Overrides` fixes author values.
`NormalizeAndValidate` and `Serialize` mutate entries, sort names ordinally, deduplicate
player names, reject player/fixed conflicts, remove empty entries and replace `Mods`.
If a later entry fails, already visited entries can remain normalized. `RemoveUnknownSettings`
preserves dictionary and retained entry identities and the order of retained player names.
The codec does not register a provider, select files or apply settings. Calls are
synchronous; callers own their documents and must coordinate concurrent access.

ExtendedData's `ModSettingsDefinition`, `ModSettingsEntry` and `ModSettingsJson`
are provided by ExtendedData.Core.dll as adapters, including observable mutations
and entry aliases. Its filesystem `Read`/`WriteAtomic`, `.modtrail.json` selection,
mission packages and Lord/host authority remain in ExtendedData. Shared application
and cleanup live in APIShared; see the mission application section below.
Offline consumers can use Content directly without loading either runtime assembly:

```csharp
using APIShared.ModSettings;

var document = MissionModSettingsDocument.CreateModDefaults();
document.Mods["Your.Mod.Guid"] = new MissionModSettingsEntry {
    PlayerSettings = new[] { "PlayerChoice" }
};
string json = MissionModSettingsJson.Serialize(document);
```

The development [dependency bootstrap](DEPENDENCY_BOOTSTRAP.md) can correct false
missing-provider warnings for selected nested plugins. Consumers keep their normal
dependency declarations; no registration or bundled APIShared copy is required.
Release readiness requires separate game and package-lifecycle acceptance of the development package.

APIShared optionally loads after Fixes for its audited
[wheat-sale startup correction](FIXES_COMPATIBILITY.md). No consumer registration
is required. Check its explicit outcome log; APIShared being present does not
prove that an unknown Fixes binary was corrected.
Supported legacy stack-load and division-based wheat hooks are corrected inside
their existing allocations; no consumer adapter or settings migration is needed.

Unused observation services do not scan or prepare events. Register player-defeat
transition observers before the first simulation tick if early transitions matter: the
first tick after the first subscriber establishes the baseline, and transition callbacks
never replay earlier losses; [state observers](#player-defeat-state) receive the current
snapshots instead. Lobby observers receive a current capture on first registration and the
known snapshot on later registrations. Marked selection observers and successful
`TryCapture` calls establish process-lived tracking demand.

### Trail containers

`APIShared.Maps.TrailContainer` (Content) inspects an SCDE map or `.trail` container
held in a caller-owned byte array. `ReadLayout` validates the magic, the six
length-prefixed preamble blocks, the optional restart field and a known section
directory tag, and returns the restart offsets. `ReadRestartData` copies the saved
restart payload; `ExtractMap` returns the embedded map with an empty restart field,
copying every other byte, including section data and unknown trailing data, unchanged.

Results are independent copies; the input is never modified. Malformed, truncated or
oversized input (default limit 64 MiB, configurable per call) throws
`InvalidDataException`. The library does not read files, decode the restart payload,
load maps or decide whether the game accepts an extracted map; test that in the game.

```csharp
byte[] trail = File.ReadAllBytes(trailPath);
byte[] restart = TrailContainer.ReadRestartData(trail);
File.WriteAllBytes(mapPath, TrailContainer.ExtractMap(trail));
```

## Player defeat state

Requires APIShared 0.24.0 or later.

Acquire the player-defeat capability through your owner-bound client, then check
whether it implements `IPlayerDefeatStateCapability`, which is independent of the
transition callbacks of `IPlayerDefeatCapability`. Register a state observer when an already defeated player in a loaded save matters:

```csharp
if (client.TryGetPlayerDefeat(out var defeat, out var diagnostic) &&
    defeat is IPlayerDefeatStateCapability states)
{
    states.TryRegisterStateObserver("defeat-state", snapshot => {
        // Dispatch UI work yourself. Verify the current session before acting.
        if (states.TryGetObservedState(snapshot.SessionId, snapshot.PlayerId, out var current) &&
            current.IsEliminated)
        {
            // Apply your own mode/participant/feature policy; state grants no control rights.
        }
    }, out diagnostic);
}
```

State observers receive available current snapshots in player order on registration,
then changed snapshots and unreadable invalidations through the service's ordered
FIFO. A registration before the first observation receives its initial states on that
tick. Callbacks run outside service locks on the FIFO-draining thread, which can be
the simulation, registering or lifecycle thread; exceptions are isolated and reentrant
publications follow the current delivery. Owner/registration order is deterministic.
State and transition registrations share the owner-local registration-ID namespace.
The state FIFO is independent of the original transition delivery: lord-death and
official-loss callbacks remain synchronous on their simulation-tick publisher,
even while another thread is delivering state replay. State is committed before
those transition callbacks, so their managed lookup sees the confirmed observation.

`TryGetObservedState(sessionId, playerId, out snapshot)` is a thread-safe managed lookup,
not a native read or an implicit observation request. It fails before the first
observation and for an invalid or ended session. Its successful result can still have
`Readable == false`; that state grants no elimination rights. `OfficialLoss` includes
a loaded loss baseline; `LordDeathConfirmed` requires a previously observed living
lord followed by its death or disappearance. A lordless baseline alone is insufficient.
`IsEliminated` requires readable official loss or confirmed lord death. Unreadable
captures withdraw the visible confirmation until readable state returns.

Snapshots are immutable and can be retained as historical values. Recheck current
state and session before acting: queued deliveries can describe an ended mission.
Unchanged observations reuse their snapshot and do not notify; `SimulationTick`
records the last state change, rather than the latest observation or saved map tick.
Session-end invalidation retains that tick. The existing transition observers still
receive no baseline replay, even when a state observer receives a loaded loss.

Keep mod-specific diagnostic analysis and logging in your mod. `UnitAccess.TryGetById`
returns `UnitLookupFailure` for this purpose and does not log rejected lookups.
Generic observation hooks remain shared; they do not create payloads without
interested consumers. Registering an observer is explicit demand for observation.

## Checked entity access and index bounds

`BuildingAccess` and `IndexBounds` require APIShared 0.49.0 or later.

Use `BuildingAccess.TryGetById(buildingId, out GameBuilding* building, out var failure)`
for an immediate building view, or pass a previously captured `GameBuildingManagerAPI`
as the first argument. Building IDs are one-based. Nonpositive IDs return
`InvalidId` before even accessing the lazy manager. A missing manager returns
`ManagerUnavailable`; an ID beyond its current capacity returns `OutOfRange` before
the SDK lookup. A failed lookup or null pointer returns `Unavailable`. Every failure
clears the output pointer; success reports `None` and passes the ID unchanged.

These helpers do not log rejected IDs. The consumer owns diagnostics and decides
whether a missing ID is expected. They neither filter `NeedsInit`/dead records nor
validate identity or owner. Use the existing game-thread/simulation synchronization
contract and consume pointers immediately; do not retain them across simulation
work or mission changes. Revalidate global identity, owner and life state before
acting. `UnitAccess.TryGetById` retains its existing equivalent unit-ID contract.

For a zero-based span index use `IndexBounds.IsValidIndex(index, span.Length)`.
It returns true exactly for `index >= 0 && index < length`; empty or negative lengths
admit no index. Unlike a game ID, index 0 can be valid. The function allocates nothing,
accesses no game state and performs no ID-to-index conversion. Keep specialized
rules for reserved slots, projectile layouts, packed native storage and identity.
Do not narrow wider integer types merely to call this `int` helper. Ordinary
already-bounded iteration does not need an additional check per element.

## Player views and control

Original-spectator views, eliminated-participant views, observer command exceptions and
spectator input control (an original spectator plays one chosen player with Vanilla input)
are described in [player views and control](PLAYER_CONTROL.md).

## Coop Trail AI start import

Vanilla's Coop Trail start (`FRONT_Multiplayer.StartSkirmishGame`, Coop branch) calls
`AIVLoader.UploadDefaultAIV` once per AI player. Unlike the skirmish branch it never
imports selected castles or sets a custom Lord configuration (AIC). APIShared is the
single owner of that upload; mods describe what each AI should receive:

```csharp
ModApiClient api = ApiShared.ForMod(MyPlugin.Guid);
if (api.TryGetCoopAiStartImport(out ICoopAiStartImportCapability import, out var diagnostic))
    import.TryRegisterProvider("my.coop.ai", request =>
        IsMyMission(request.CoopTrail, request.CoopMission)
            ? new CoopAiStartContribution(BuildPlans())
            : null, out diagnostic);
```

- Providers run on the Unity thread inside the native multiplayer initialization of
  each Coop start attempt (`CoopTrail` 1-4, zero-based `CoopMission`), before the AI
  upload loop. Read only prepared in-memory state; confirm selection, session and
  host authority yourself. Every peer must derive the same plans from the same data.
- A `CoopAiSlotPlan` names the 1-based player ID, the Lord type Vanilla uploads for
  the slot, the castle source and an optional `EngineInterface.AILordConfigTransferData`.
  Explicit candidates are imported in order into bank `PlayerId - 1`; the AIC follows.
  No additional AIV reset is performed. Slots without a plan keep Vanilla's upload.
- Mark a plan incomplete when only a prefix of the candidate list is known, such as
  the single candidate Vanilla's lobby data transmits. Complete plans from several
  providers must be identical; incomplete plans must be prefixes of the complete one.
  Contradictions, provider exceptions, a changed Lord type or a repeated upload abort
  the start with `InvalidOperationException` instead of starting with Vanilla castles,
  so validate earlier at your own start button.
- `ConfirmedCandidateCount` (constructor overload) states how many leading candidates
  you confirmed against data every peer shares. A complete list you could compare only
  partly, such as a packaged list checked against Vanilla's single transmitted
  candidate, may confirm fewer; a fully confirmed complete plan whose leading
  candidates match then supplies the import. Existing plans confirm all candidates.
- Validate at the start button with the preview the same capability object provides:

```csharp
if (import is ICoopAiStartPreviewCapability preview &&
    preview.TryPreview(coopTrail, coopMission, out CoopAiStartPreview result, out _) && !result.Succeeded)
    BlockStart(result.Failure);
```

  The preview runs every provider with `request.IsPreview` set and combines the plans
  without importing anything; `PlanFor(playerId)` shows the plan that would be imported.
  Answer a preview with the plans you will supply for that start, for example a list a
  pending host synchronization will transfer.
- Registrations are permanent; return null to contribute nothing. Plans exist only for
  the current attempt. The capability requires the mission lifecycle.

## Mission settings and presets

Mission settings preparation, personal values, settings participant diagnostics, presets
without SerpsModsHost, settings search, load/save requesters and settings locked during a
mission are described in [mod settings integration](MOD_SETTINGS.md).
For an expected rejection during save selection or confirmation, see
[load/save requester integration](MOD_SETTINGS.md#loadsave-requester-integration).

## Optional game-mode permissions

For a same-mission restart, wrap the complete preparation and loading action in
`MissionRestart.Run(ownerGuid, action)` on the Unity thread. This requires a ready
gameplay mission. For a direct multiplayer reload in its retained Steam lobby, call
`MissionRestart.TryValidateMultiplayerMap` on every peer before acknowledging the
restart. Supply the actual `StartGame` arguments. This read-only check requires a
completed new-map start, the same participants and launch configuration, and the
unchanged locally confirmed map. The consumer owns commit coordination. APIShared
revalidates the committed load and retires its authorization with that attempt.
A new lobby uses normal map readiness.

The dedicated Skirmish restart and the confirmed in-game menu
restart already use this boundary; opening or cancelling confirmation does not.
Nested calls share one attempt. Other launches must use their normal entry points.
Restart authorization retains the source's Customize provenance,
including saves restored without ExtendedData; network and native facts are captured
again. An incompatible native family cannot inherit the source's gameplay permission.

The source receives an ordinary `End(Replaced)` with an immutable
`ReplacementContext`. Its `RestartedFromSessionId` identifies the source session;
the destination has its own session ID and `IsRestart`, and is a new game even
when the source was loaded from a save. Settings owners can transfer their
existing context to this destination instead of leaving/re-entering a preset.
Preserve working values, source attribution, locks and personal state; do not
reload source defaults while `MissionRestart.IsInProgress`. Release transferred
ownership on destination failure or actual departure. Delayed MP-client loading
retains the destination attempt until managed completion; no second transport or
disk snapshot is introduced. Gameplay runtimes still receive normal end/start
notifications and must perform their usual cleanup. See the
[restart contract](../src/Missions/MissionRestart.cs).

Read `MissionLifecycleNotification.Context.Mode` for the event being handled. Use `GameModeHelper.Capture()` for a current snapshot where appropriate. Capture itself applies no permissions. Construct `GameplayModActivationProfile` with your own GUID, allowed contexts and `allowRealMultiplayer`, then call `GameplayModModePolicy.IsAllowed`. You can instead implement your own policy directly from the snapshot.

The built-in optional evaluator rejects unknown modes. APIShared's own captures never leave an origin conflicting: unusable provider evidence is ignored, the mode is decided from the game's own data and the decision is logged. Its existing contexts do not offer a tutorial permission. These defaults do not prevent a third-party mod from making its own informed policy decision without the evaluator. APIShared contains no author-specific GUID or feature-permission tables; consumers own those decisions.


For a cached runtime decision, retain a `GameplayModeGate(profile)` in your static
runtime. Feed `gate.Update(notification)` from initialization, start and end callbacks
**before** your own feature work in that callback. Read `gate.IsEnabled(configuredValue)`
when applying the feature. End clears the mode; ready-session replay is supported.
The gate installs no hooks or observers and does not change lifecycle ordering.
`StateChanged` runs synchronously after an allowed/blocked transition and isolates
each listener's exception. Runtime permission and settings editability are separate.

### Optional inactive-setting backgrounds

Use the same profile in `System_ModeAvailability.ConfigureDefault(profile)` before
registering your settings view model. Override individual setting/group keys with
`Configure("some.key", featureProfile)`; use `Configure("local.hotkey", null)` for
local preferences that should stay neutral. `ConfigureNetworkVariant(key, false)`
or `true` distinguishes separate singleplayer/multiplayer values without changing
how the consumer selects them at runtime. No particular GUID or mod pack is required.

Bind `shared:ModSettingsMode.Availability="{Binding System_ModeAvailability}"` on
your page root. Put `shared:ModSettingsMode.Key="some.key"` on a logical `Grid` row.
The key can also bind to that row's `ModSettingsSearch.Key`; search itself is optional.
APIShared inserts a noninteractive `#20FFCC66` background beneath the existing row,
leaving its search style and controls intact. Bind one heading to
`System_ModeNoticeText` / `System_ModeNoticeVisibility`. The optional
`System_ConsumerModeNoticeText` / `System_ConsumerModeNoticeVisibility` pair uses an
existing direct-launch notice when one is visible; include the legend in your notice
provider if you use that combined heading. The direct-launch and Trail-source notice
bindings are also available separately.

The preset view model refreshes presentation when the settings hub changes or access
is refreshed. It uses existing menu evidence and authoritative mission snapshots.
Menu families can be ambiguous: a row is tinted only if **every** possible target
excludes it. No selected target and mixed decisions remain neutral. Explicit trail
settings retain possible customized contexts. This UI status never grants runtime
permission, changes values, disables controls or replaces host/client and trail locks.
Independent pages can instead own a `ModSettingsModeAvailability`, use `GetState(key)`
for observable row state, and supply `SetPreview(contexts, multiplayer)` or
`SetMission(snapshot)` on the Unity UI thread. Consumers own policy and localization;
the built-in compact legend has English and German fallbacks.

## Observing a group building attack

Use [`MeleeAttackPointEvents`](AI_MILITARY.md#observing-melee-building-orders)
when observing whether an executed group order found a melee point around a
building. Register during native startup and check the return value. The
observer is shared with other mods and leaves the executed order intact.

## Agreeing on simulation features

Register with `SimulationAgreement.Register` once on the Unity thread at plug-in
startup. Use the same owner GUID and feature ID on every supported installation.
Report actual hook availability in a side-effect-free callback. The apply callback
must publish the supplied activation synchronously without installing or removing hooks.
A required feature rejects missing registrations and mixed readiness. An optional
feature receives `false` on all peers when any peer lacks its registration or is
unready. Use the admitted value for sending and receiving simulation commands for
the whole match. When an active
feature detects a runtime loss, call `SimulationAgreement.ReportFault` to stop the
world through the shared terminal boundary.

Starting with APIShared 0.87.4, use the overload accepting owner GUID, feature ID and cause code to identify which
check failed. The three identifiers use 1–96 ASCII letters, digits, dots,
underscores or hyphens. Feature IDs can also contain slashes. Pass the original exception and an already observed map
tick when available. The originating log records that detail and the receiver logs
the identifiers under the same fault reference. Older peers still accept the
ordinary stop message. The message-only overload continues to stop the agreed
world and record its local reason.

## Multiplayer repair boundaries

### Registering a complete repair participant

From 0.89.0 use `APIShared.Multiplayer.MultiplayerResync` on Unity after
native initialization, before the first world or resolved lobby. Register once
per process on every peer. Keep state in a process-owned service.

```csharp
var deadline = ResyncState.Counter();
if (!MultiplayerResync.TryRegister(ownerGuid, "deadline", 1, deadline,
    out var registration, out var reason))
    throw new InvalidOperationException(reason);
```

Reset on mission changes. Check `registration.CanSimulate` in external MP
hooks. Assign `deadline.Value` using map ticks. Use `ResyncState.Map(capacity)`
for stable identity keys or `ResyncState.List(capacity)` for ordered values.
Publish new immutable copies. In-place changes would leave cached bytes stale.

For custom records pass maximum bytes, capture, prepare and commit followed
by `out reason`. Optional `started` and `completed` callbacks are registered
atomically. Use `freeze` with `captureAtStart: true` and positive order only for
state frozen before invalidation. Use `TryRegisterRebuild` for derived caches.
The cohort is required. Optional gameplay uses the existing simulation
agreement and an identical record with empty state when disabled.

Managed states participate in drift detection. Custom codecs may specify
`checkpoint` and `automatic: true` for pure canonical snapshots. The same
peer and record must differ across two complete adjacent reports.
The host requests one Vanilla repair when the participant list, command
queue and current native reports admit it. A native mismatch takes priority.
Persistent drift after an automatic request is logged and cannot trigger
a retry until two consecutive complete checkpoints agree again. A new
divergence must then pass both checks. Vanilla repairs remain independent.

### Legacy callbacks

`MultiplayerResyncEvents` requires 0.62.0. Register both critical callbacks after
native initialization and before the first world; registrations last for the process.
They run in order/owner/ID order on the engine-serialized native caller thread,
outside registry locks. They are not Unity dispatch and have no replay or cancellation.
Start runs before executed Chore54; completion runs after executed Chore67.
Serialization and size queries do not notify consumers. A local abort never invents
a completion callback. Callback exceptions stop the agreed simulation feature.

Use these boundaries to suspend and reset consumer-owned deterministic state on
every peer. They do not transfer mod state or change native repair data.
`IsInProgress` is false inside successful completion callbacks so consumers can
rearm their admitted gates; a failed callback restores the terminal fence. Do not
start an engine run, load or save from these callbacks. `CheckIntegrity()` is a
side-effect-free startup/admission probe, not a per-tick query. Combine readiness
with `SimulationAgreement` for simulation-changing consumers.

### Host-authoritative mod data during repair

`MultiplayerResyncData` requires APIShared 0.65.0. Register each record once
on the Unity thread after native initialization. Use the same owner GUID, record
ID, schema version and declared maximum on every peer. The owner GUID and record
ID each accept 1 to 96 ASCII letters, digits, periods, underscores or hyphens.
Use `auto-send-rules` for a feature prefix, since `/` is outside that character set.
The first resolved multiplayer lobby closes registration for the process. Use a gameplay
package with `NetworkMode=1`. Active records form one required cohort in the
multiplayer simulation agreement. Check the return value from registration and
include readiness in your gameplay feature admission.

1. `capture` returns a deterministic byte snapshot. Return an empty array for
   an inactive record. The client captures at executed repair start and the
   host captures after Vanilla reaches the repair completion boundary.
2. `prepare` validates the host bytes against the locally repaired world and
   builds a private replacement. Prepare all state here and keep simulation
   unchanged until commit.
3. `commit` publishes the prepared state. This callback must be short,
   non-allocating and non-throwing. Rearm any suspended simulation hooks in the
   existing `MultiplayerResyncEvents` completion callback.

These callbacks run on the native caller thread under the engine monitor.
Keep Unity APIs, nested engine runs, saves and loads out of the callbacks.
Registration is retained for the process. Use your own mission lifecycle to
scope state and your own save record for persistence. The service accepts up
to 1024 records in 0.89.0 (32 previously), with 16 MiB per record and
a 128 MiB in-memory cache for serialized records on each peer. The cache
budget does not limit total snapshot size. A larger repair uses one private
temporary file on each peer that needs it, with automatic deletion on close.
Frozen data is never recaptured. A client may temporarily store both discarded
local data and incoming replacements on disk. Allow enough space for both.
Unavailable storage, damaged data or a provider failure stops the repair
before publication. Prepared replacements, capture results, protocol buffers
and the managed heap need additional memory. Keep them compact.
Protocol 5 requires the same manifest on all peers.
Declare the consumer's actual bound; increasing the shared ceiling does not allocate
that capacity eagerly or change the chunk size. Larger snapshots use the same
versioned, hashed, bounded-window transfer. Peers must admit matching record
identities, schemas and declared sizes before entering the world.

The host sends record lengths and SHA-256 digests on Steam's reliable
channel. Clients reuse matching local bytes and request whole changed records
in bounded windows. The host waits for every admitted human peer to finish
preparing before it publishes its own replacements and releases Vanilla's
completion command. Each client publishes just before executing that command.
APIShared 0.86.0 permits long transfers while they make validated progress.
The 90-second deadline measures inactivity, separately for each unfinished peer;
an active peer cannot conceal another peer's stalled transfer. The host notifies
all clients of accepted progress, including clients already waiting with matching
data. Repeated handshakes or progress notifications do not renew deadlines.
There is no absolute duration limit for a steadily advancing transfer. The internal
wire protocol changes the cohort digest, so older and newer implementations cannot
admit the same repair cohort; consumer signatures and record schemas are unchanged.
Long transfers display mod payload in MiB on the existing resync bar. The host
counts bytes sent across all peers. Each client shows received and requested
bytes. The normal ESC menu and its quit confirmation remain available.
A changed roster, an exceeded inactivity deadline or a provider failure stops
the agreed world through the existing terminal boundary. The guarantee
requires the supported native image and matching gameplay packages.

Use the owning service's existing integration for
[per-building tables](BUILDING_STATE.md#usage) and
[butchered Hunter prey](HUNTING.md#missions-and-multiplayer).

#### Checkpoints and deterministic reset

Use the overload taking `MultiplayerResyncRecordOptions<TPrepared>` to opt into
diagnostic comparisons. `CaptureCheckpoint` runs at published simulation ticks
divisible by 200 outside a repair. Return canonical bytes within the registered
bound. The callback runs under the engine monitor and must only read state.
It can use a smaller snapshot than the repair capture when the omitted fields
have no effect on future simulation. APIShared compares matching ticks in the
admitted world and reports mismatches to the host.

The default `HostStateRequired` policy transfers the host snapshot. To allow
an explicitly selected deterministic rebuild, register `ResetOrRebuild` and
provide `PrepareReset`. A `null` capture selects this operation, while an empty
array is a valid snapshot passed to the usual `prepare`. Reserve one byte in
the declared bound for this policy. Use `null` only if all peers, including the
host, can safely publish the rebuilt state. An error in capture, transfer or
preparation still follows the repair failure path. Checkpoints always return
bytes, regardless of the selected policy.

#### Early capture for frozen records

`TryRegisterEarlyCapture` (0.67.0) captures the host record after the
`MultiplayerResyncEvents` start callbacks, before executed Chore54. Choose it
for a private record whose writers are already suspended and whose canonical
bytes stay valid through the repair. For example, a mod can capture frozen
wall deposit history early and filter it against the repaired grid in
`prepare`. Use ordinary `TryRegister` for snapshots that read changing or
repaired native state. Use the same registration mode on every peer.

When every record opts in, the host can advertise the manifest during the
Vanilla repair. Clients with matching bytes can validate against their
repaired world and confirm readiness while the host waits for Vanilla's
acknowledgements. If a client requests changed bytes early, the host holds
the request until its native completion gate. With a mix of early and
ordinary records, the host captures opted-in records at repair start and
sends the combined manifest at the completion gate.

## Multiplayer actions and messages

Stable channels require APIShared 0.79.4 or later. The legacy typed Chore and message
APIs require 0.7.0 or later, and the legacy authenticated Chore API requires 0.23.0 or later.
Neither SerpsModsHost nor ExtendedData is required. Follow the [package requirements](#example-package-requirements)
for dependency declarations, the complete central installation and `Private=false`
references; never bundle your own APIShared DLL with the mod.

### Chore quick start

1. Define a packet with an explicit MessagePack formatter, stable global object IDs
   and a desired state, such as `BuildingGlobalId` and `DesiredEnabled`.
2. Obtain `ApiShared.ForMod(yourPluginGuid).Network` and call `RegisterStableChore<T>` once
   from the Unity-thread `LibraryLoaded` entry after Extender built-in registration.
   Wait for APIShared initialization and retain the channel in your process-owned runtime.
3. Supply deterministic validation and execution callbacks. Check current session,
   protocol and ownership; use synchronized state for `IsEnabled` and `Validate`.
4. At the button/key action, call `channel.Send(packet)` and inspect its result.
   Apply the effect only in the receiver, which also executes on the sender.
5. Post copied UI/log snapshots with `Network.TryPostPresentation`; keep gameplay
   execution synchronous in the Chore callback.

Use the [compiled networking example](../examples/ThirdPartyMod/NetworkingExample.cs)
as the starting point. Its helpers are not automatically wired into `ExamplePlugin`:
call `NetworkingExample.Register` from your own initialization path above, supply your
session/ownership checks and gameplay callback, and route your button to `OnButton`.

### Registration and Chore execution

Register once on the validated Unity thread after Extender built-in registration
and APIShared initialization. Every peer needs compatible mods, packet schemas and
explicit `[MessagePackFormatter]` implementations. Keep registrations unconditional
and use logical feature activation. Channels and subscriptions live until process exit.

Use a Chore channel for gameplay-changing button/key actions. Options support a
payload limit, logical activation, deterministic validation and Unity-thread diagnostics.
Never apply the effect immediately at the button: Chore receipt executes the same
handler synchronously on every peer, including the sender. Use global IDs and
desired states, not local selection or a blind toggle. The consumer owns current
session/epoch, ownership, costs, protocol compatibility and operation deduplication.
Gameplay callbacks must not touch Unity/Noesis or log directly; publish copied
presentation snapshots separately with `Network.TryPostPresentation`, without an
inline fallback. Existing dedicated receivers can use `ChoreTransport.IsChoreDelivery`
before runtime checks. A known Steam delivery is rejected. Missing
Steam identity on this dedicated type is transport classification, not verified
player authorization; payload PlayerId is not proof of origin.

Chore `IsEnabled` and `Validate` must return the same result on every peer for the
same packet. Every peer, including the sender, evaluates both synchronously when
the Chore is received, so read synchronized game or lobby state there, never a
per-machine setting, local selection or UI state. A peer whose `IsEnabled` returns
false drops the packet before `Validate` and execution while the other peers
execute it, so the simulation diverges; APIShared performs no retry or
resynchronization ([receive policy](../src/Networking/PacketReceivePolicy.cs)).
The first such drop on each channel is reported once through the channel's
`Diagnostic` callback; later drops on that channel and `Validate` rejections are
not reported. `Send` checks `IsEnabled` on the caller and returns `Disabled`
without submitting.

### Submission limits and results

`NetworkSendResult.Submitted` reports local submission. Consumers that require
execution or confirmation from every peer need their own acknowledgements. Larger
synchronized batches need a consumer protocol for splitting and reassembly.

### Stable network channels

Use stable channels for new custom multiplayer protocols. Choose the method by
what the receiver does.

| Method | Use when |
| --- | --- |
| `RegisterStableMessage<T>` | You send lobby, session or presentation data over Steam. The receiver runs on Unity and gets the verified Steam sender. |
| `RegisterStableChore<T>` | You need a tick-synchronized gameplay action and the action does not rely on identifying the issuing player. |
| `RegisterStableAuthenticatedChore<T>` | You need a tick-synchronized gameplay action and ownership or permissions depend on who issued it. Verify the native issuer against your gameplay rules. |

For example, `api.Network.RegisterStableMessage<MyPacket>("settings/request", 1, Receive)`
uses the GUID passed to `ApiShared.ForMod`. Each route is identified by its case-sensitive
owner and name, transport and nonzero protocol version. Owner and name each fit in
96 UTF-8 bytes. Give the route a persistent name and increase its version when its
wire format or semantics change incompatibly. Register required routes on every peer
before entering a lobby, regardless of local settings or whether a feature is enabled.
Registration order can vary across peers. Unknown routes or versions are discarded
before the payload reaches its typed formatter. By default stable routes must match
on all peers even when `IsEnabled` is false. A stable Steam message may set
`MessageChannelOptions<T>.RequiresPeerAgreement` to false if a missing or different
version only disables optional behavior, for example displaying a map ping. Every
stable Chore and every message required to prepare or run the simulation must match
on all peers. Declare gameplay mods as `NetworkMode=1` in the Extender manifest.

Send on Unity. Both stable Chore variants require the audited native backend and a
valid local player identity. They execute synchronously in simulation, including on
the sender. The route header consumes part of the 1,200-byte Chore limit. Check
`MaximumBodyBytes` with your largest supported packet before migrating. Steam limits
the complete message, including its headers, to 512 KiB. Split larger messages in your
protocol. Apply the same session, authorization and deterministic validation rules as
for other channels.

**Migrating an existing protocol.** Update the sender and receiver together and
deploy the updated mod and APIShared on every peer. The newer API uses a different
wire format. Keep an existing protocol on its legacy API while its wire format
must remain compatible or it needs to access the numerical `PacketId`, send from simulation/native
callbacks or use a payload that has yet to be adapted to the smaller Chore body.
Moving a send to Unity can change its simulation tick. Read and verify the send
context before making that change. `DrainParkedStableMessages` is for a coordinated
multiplayer load owner while the normal receive path is parked between lobbies.

**For legacy routes**, call `ReservePacketTypes(typeof(A), typeof(B))` once on Unity
before registering the legacy handlers or loading settings. Use the same list and
order on every peer. Reservations retain Extender numbering, which still depends on
order across mods. APIShared compares the legacy mappings, required stable routes
and transport readiness before multiplayer launch. Legacy `RegisterChore<T>` and `ChoreTransport.TrySend`
preflight the Extender's 1,200-byte limit including its two-byte ID. Keep the packet
and formatter output unchanged through submission because the Extender serializes
it again.

### Authenticated Chore channel

Requires APIShared 0.23.0 or later.

`RegisterAuthenticatedChore<T>(id, execute, options)` registers a Chore channel whose
sender is verified from the executing native slot. Register it with the same startup/order and
explicit-formatter requirements as a regular Chore channel; one packet type cannot have both
a regular and an authenticated Chore handler.

`AuthenticatedChoreMessage<T>` provides the packet, `SenderPlayerId`, native
`CommandId` and final `ScheduledTick`. The source is checked against both the active
native pending slot and executing issuer, independently of payload player IDs and
the local viewpoint. A shared managed scope binds the native body and exact packet
ID before deserialization. Nested dispatches cannot inherit a different packet's
identity; the native tuple must remain unchanged after validation. Known Steam deliveries, missing context or unsupported native
layouts are rejected. `ScheduledTick` is not a session token or operation identity.
Consumer `ValidateReceive` runs after this capture, synchronously in simulation
context; it must still validate the current session, authority, rights and live
object identities. A verified participant is not automatically permitted to control
another player. `ValidatePayload` runs on send and receive. Validation must not
mutate the packet or simulation; dispatch only the actual action in `execute`.

`Send` serializes once and calls the validated raw SE Chore path, with no Steam
fallback. It requires Unity and a real local player in 1..8 whose ID matches the
native enqueue view under the engine monitor. A foreign report viewpoint rejects
submission instead of impersonating that owner. `IsAvailable` reports technical
reader/dispatcher/adapter readiness on the initialized Unity thread, not peer agreement
or control rights. Other threads receive false without game-state reads; off-thread
`Send` rejects before consumer activation, validation or serialization. Submitted still
means local submission only; no acknowledgement, retry or immediate gameplay
effect is implied. Both stable Chore variants also use this submission path.

The adapter is deliberately tied to audited native layout and loaded SE method
contracts; see [native update requirements](../UpdateToNewDLL.md#authenticated-chore-context-and-submission).

### Native readiness proofs

Create one `NativeReadinessProof` per outgoing proof stream. Call `Begin` with a
snapshot of peer Steam identities and world nonces, plus the local identity and
current token and attempt. Feed `TryAccept` the authenticated transport identity
and each peer's receipt. A ready result requires every peer to agree with the
local receipt on both native command ID and scheduled tick. Conflicting receipts
from one peer mark the attempt as mismatched, even if a later duplicate matches. Clear the proof at
session end or when outgoing readiness is invalidated. Serialize access with
your existing protocol lock. Consumers still own channel registration,
world-token issuance, replay checks and execution receipts.

### Control-plane messages

Use `RegisterStableMessage<T>` for new control-plane data and presentation protocols.
The stable receiver starts with a privately deserialized payload. The legacy
`RegisterMessage<T>` receiver snapshots the payload with a MessagePack round trip.
Both support an optional pure `Snapshot` callback that must also copy any shared
mutable descendants. Enabled checks,
validation and receipt run after FIFO Unity dispatch. Revalidate session/generation,
roster and host authority using `message.SenderSteamId` then. Missing identity or
dispatcher causes a drop; no foreign-thread execution or inline fallback occurs.
Options also support a send-body limit and isolated Unity-thread diagnostics.
`SendToGame` supports the Extender's `instantMessage` option; `SendToPlayer` uses a
1-based game player ID. `SendToLobby` explicitly uses current active-lobby human
peers even during the lobby/map transition. `SendToSteamPeer` sends directly on
reliable Steam channel 2 without resolving a stale game player. Broadcast excludes
the sender. Sends require the initialized Unity thread and remain local results;
partial broadcast failure cannot undo messages already submitted to other peers.

## Script Extender bugfixes

APIShared corrects selected Script Extender defects without consumer registration; see
[Script Extender fixes](SCRIPT_EXTENDER_FIXES.md). Save handlers in particular receive
`SaveContext.IsSaveFile=true` with a null `FilePath` for synchronized native saves, including
autosaves; branch on the explicit context rather than assuming autosaves are maps.
The optional [internal early producer](SCRIPT_EXTENDER_FIXES.md#internal-early-save-context)
pins only explicitly queried normal/editor saves and adds no public consumer query
or native-save permission. Unqueried ordinary save callbacks retain their existing context.

## Plugin entry points with optional APIShared

Optional consumers requiring APIShared 0.7.1 or later may call `SavegameModSettings.ExcludePluginFromAutomaticSettings(typeof(MyPlugin))` after dependency validation and before settings registration, instead of applying the exclusion attribute to their independent bootstrap type. This thread-safe registration is idempotent, applies to derived types and lasts until process exit. The exclusion applies only to the registered type and its derived types. Set your consumer's minimum APIShared version to 0.7.1 or newer when calling this method.

## Versioned save data

Store per-mission mod state in saves with `APIShared.Savegames.VersionedSaveData` instead of a
raw `ModSaveDataAPI` handler when the data must survive mod updates and downgrades. Register
once at startup with your own identifier, record version, minimum reader version, known entry
names, a capture callback and a load callback. Apply delivered entries when your mission state
is ready, and treat `NoRecord` as a new mission. Follow the
[record-version migration policy](SAVE_DATA.md#record-version-migration-policy) when the
format changes, and add a legacy reader when you keep an identifier that already holds data.
See [Save data](SAVE_DATA.md) and the [compiled example](../examples/ThirdPartyMod/SaveDataExample.cs).
For required atomic records, the [route-binding preflight](SAVE_DATA.md#required-atomic-simulation-records)
distinguishes a framework producer from a conditional SE provider without starting a save.
Consumers coupling early `Prepared` state to mission lifecycle notifications can use
`VersionedSaveLoad.MissionSessionId`; require the provider build exporting that getter
and follow its [association contract](SAVE_DATA.md#associating-archive-callbacks-with-a-mission-attempt).
For a record that must veto incomplete destination replacement, explicitly enroll
its handle through `client.CriticalSaves` during initialized Unity startup, before
any world/archive load. Supply private prepare/release callbacks, a known reserved
marker and its supported reader floor; the record must provide `Prepared`, use
`SaveGamesAndMaps` and declare `SimulationRelevant`. Request shared NativeStorage
before its first registration when needed. Follow the authoritative
[protected participant workflow](SAVE_DATA.md#opt-in-protected-save-participants)
for same-thread callbacks, original-marker observations, SP/editor limits and
process lifetime. The compiled example keeps this opt-in separate from ordinary registration.
The cohort defaults to 8 MiB of encoded records in total. A 16 MiB aggregate requires
explicit consent from every joined source; default/internal sources keep 8 MiB, and
record/entry limits do not change. See the same protected workflow for the typed
`CriticalSaveAggregateBudget` option, snapshot timing and lower-ceiling behavior.

Keeping an identifier and adding a legacy reader only decodes that record; neither
it nor critical enrollment atomically transfers stock, cargo or authority to
another service. Retain private ledgers until a complete lossless migration is
verified. Continue applying ordinary loaded state at its supported lifecycle
boundary; do not add a competing native save hook.
Framework implementation work should follow the
[managed Trail metadata and limits](SAVE_DATA.md#internal-managed-trail-producer-metadata).

## Steam game dependencies

### Loader-based registration on Script Extender 2.15

Declare `SteamAppDependencies` in a client-side asset mod's `info.json`.
The following example requires access to Stronghold: Definitive Edition.

```json
{
  "GUID": "Example_SH1Graphics",
  "Name": "Stronghold graphics",
  "Version": "1.0.0",
  "Manifest": 0,
  "NetworkMode": 0,
  "SteamAppDependencies": [2140020]
}
```

Prepare the loose Workshop package with APIShared's
[packaging tools](WORKSHOP.md). They place a gated loose asset mod inside its
own neutral wrapper. The author only adds `SteamAppDependencies` to the
asset manifest. A nonempty array of positive integer Steam App IDs activates
this preparation. Missing or empty declarations keep ordinary asset packaging.

For a manual distribution, create the same layout in `BepInEx/plugins`.

```text
BepInEx/plugins/
  ExampleGraphics/
    info.json
    SteamAssets/
      Example_SH1Graphics/
        info.json
        Override/
```

Use the existing asset GUID inside the payload. The wrapper's `info.json`
uses a separate GUID and declares the relative path explicitly.

```json
{
  "GUID": "Example_SH1Graphics.APISharedSteamAssets",
  "Name": "Stronghold graphics loader",
  "Version": "1.0.0",
  "Manifest": 0,
  "NetworkMode": 0,
  "Dependencies": [{ "GUID": "APIShared_Serp", "MinimumVersion": "0.84.0" }],
  "APISharedSteamAssets": "SteamAssets/Example_SH1Graphics"
}
```

A manual package can use `SteamAssets/Example_SH1Graphics.semod` with
`info.json` at the archive root. The wrapper contains a single payload and
passive metadata. Keep all overrides, patches, localization files and
`Scripts/init.lua` in the payload. Both layers must be client-side asset
manifests and contain no DLLs. Declare any ordinary dependencies required by
the payload on the wrapper so SE can check them before launch. The wrapper
represents installation, and its presence gives no guarantee that Steam
authorized the payload. A directly discovered mod cannot declare a hard
dependency on the nested payload GUID.

APIShared checks every declared app on the Unity main thread and registers the
payload through SE only if every check succeeds. On startup it queries an
already available Steam session or retries unavailable results at Steam's
initialization event. A denied or unavailable payload stays inactive for the
rest of the process. Validate that registration occurs before your resources
are first loaded. Overrides already cached before the loader runs may require
moving the assets to a later-loading surface. Steam access may be temporary.
The gate covers in-game registration, and the delivered files remain on disk.

When updating an existing installation, remove its old directly discoverable
folder or `.semod` through the normal update or uninstall process. A top-level
asset carrying the old declaration can still load through stock SE. The
wrapped payload stays inactive without a compatible APIShared installation.

### Features loaded directly by DLL mods

For a DLL mod, retain its ordinary manifest and apply the result to local
features in code, for example on the Unity thread after Steam initializes:

```csharp
using APIShared;
using APIShared.Steam;

var steam = ApiShared.ForMod(PluginGuid).Steam;
if (steam.GetAppAccess(2140020) == SteamAppAccess.Available)
    EnableLocalGraphics();
```

`NotAvailable` means Steam answered that the active account lacks access.
`SteamUnavailable` means the query could not run, for example before the
Steamworks session is ready. Code can retry after the Extender's
`OnSteamworksInitialized` Post event. An asset package skipped at startup
can be retried by restarting the game with Steam available. Access reported by
Steam may be temporary and says nothing about local installation. Keep local
Steam access decisions out of synchronized gameplay.

See [startup diagnostics](DEPENDENCY_BOOTSTRAP.md#steam-app-dependencies)
for startup troubleshooting.

## Workshop package cleanup

APIShared cleans its own previous releases through the contract-validated Extender staging
path. Foreign maps remain Extender-managed. Inventory schema, historical hashes
and preservation rules are in [Workshop cleanup](WORKSHOP.md#workshop-package-cleanup).

## Loose Workshop packages

Follow the [first-upload guide](WORKSHOP.md#upload-your-first-mod-to-steam-workshop)
to package your mod and publish it with the included uploader.
The [Workshop guide](WORKSHOP.md) covers publishing, prerequisites, manifests,
bootstrap maps, consent, embedded-copy replacement, the
[installation at the next game start](WORKSHOP.md#installation-preloader-swap) and
Windows/Proton limits. An update replaces each plugin folder as a whole; if your mod
keeps player files inside its plugin folder, declare them in a
[keep list](WORKSHOP.md#keep-list-apishared-keeptxt), or store them below Documents instead.
`ApplyAsync` stages the change and returns `AwaitingRestart`; the game is not closed.

## HUD integration

Choose the independent side-HUD capability for actions that do not depend on troop
selection. For the small Vanilla troop-action field, use
`APIShared.Presentation.TroopActionHud.TryRegisterButton`; APIShared places registered
actions directly while they fit and provides HUD pages on overflow. For the
separate strip beside Control Groups, use the Unit HUD's optional action-button
interface. [HudExample](../examples/ThirdPartyMod/HudExample.cs) shows these registrations
using only public APIs.

Keep stable owner-local IDs and return fresh unattached controls from factories.
Use the supplied HUD resource scope and player colour rather than retaining transient
contexts or computing screen coordinates. Keep logical handles when you need to update
visibility, enabled state, text or content. APIShared owns layout and paging; your mod
owns command authorization and multiplayer synchronization.

Factories and commands run on the Unity thread and must not block. Troop descriptions
use Vanilla rollover text. Side buttons use the shared popup by default. Its text
follows the button's HUD scale even when Noesis opens it in a separate view.
See the [catalog](API_CATALOG.md#side-hud-buttons) for layout, refresh, failure,
tooltip and notification contracts.

### Troop selection categories

Use the owner-bound `TryGetUnitHudPresentation` capability to register a category
on `UnitHudSurface.TroopSelection`. The shared HUD applies a group click to one
complete selection readback. If a selected unit can no longer be resolved, the
click leaves the selection unchanged. A custom group that has no current members
also leaves it unchanged and emits no category interaction.

Left-click keeps only the clicked group's members. Right-click deselects those
members. For a carrier type split by a custom category, the stock group applies
these actions to its unclaimed members.

If the game temporarily cannot read the complete selection, the HUD keeps its
fallback counts for the unreadable units. It rebuilds the grouping when those
units become readable, including when the selected IDs and types stay the same.

### Side-HUD overlays

With APIShared 0.37.0 or later, call `APIShared.Presentation.SideHudVisibility.TryGetState` with the current
`MainViewModel` on the Unity thread. An overlay can opt into staying visible for
`HiddenByHudMode`. This state requires an active in-game view, the Vanilla HUD
mode switched off, and the independent side-HUD flag still enabled. Briefing,
the game menu and mission-over screens report `Hidden`. If the query returns
`false`, use your overlay's ordinary visibility rules without the exception.

Read once when attaching the overlay, then refresh on `PropertyChanged` for
`Show_InGame`, `Show_InGameUI`, `Show_HUD_Extras`, `Show_HUD_Briefing`,
`Show_HUD_IngameMenu` and `Show_HUD_MissionOver`. Reattach the subscription when
the view changes. Overlay activation, popup conflicts and session cleanup belong
to the consumer. Registered side-HUD buttons keep their existing visibility rules.

### Vanilla action-field registration

`TroopActionButtonDefinition` supplies the command, localized rollover text and a
factory for an unattached Vanilla-styled Button. APIShared controls the button's
command, enabled state and visibility. Keep the returned handle and call
`SetVisible(true)` only when the feature applies; new registrations start hidden.
Priority is nonnegative and followed by owner GUID and button ID for stable ordering.
Use `RequestButtonRefresh` when sprite/style content must be recreated; prefer the
handle's simple setters for visibility, availability and rollover text.

Use a context callback to close consumer-owned UI when the own-selection context is
lost. Page placement is separate from context availability. Ordinarily APIShared
publishes the provided rollover text, including over a disabled button. Supply a
hover callback only when your mod owns the complete rollover, such as an icon or
cost metadata; it must handle false when the button is hidden or the HUD ends.

Legacy XAML hosts retain their original two-slot behavior and are not reparented into
additional pages. Migrate those contributions explicitly to the typed factory
registration; remove their old host and layout binding so the same action is not
registered twice.
The split navigation button advances through pages with its upper right arrow and
goes back with its lower left arrow; both wrap. The first page retains Vanilla
actions, and an action click keeps the chosen page. Consumers do not implement
navigation or a layout of their own. The full placement, reset, lifecycle and
failure contracts live in
[the catalog](API_CATALOG.md#vanilla-troop-action-slots-and-pages).

### Unit HUD sprites in another player's colour

Requires APIShared 0.24.0 or later.

A spectator or control feature that shows another player's units can lease the unit HUD
sprite colours instead of hooking `MainViewModel.UpdateUITroopSprites` itself:

```csharp
if (!UnitHudSpriteColours.TryLease(MyPlugin.Guid, viewedPlayerId, out string reason))
    Logger.LogWarning(reason); // e.g. another mod holds the lease
// ... later, when your view ends:
UnitHudSpriteColours.Release(MyPlugin.Guid);
```

Call both on the Unity main thread, for example from your perspective-change handler after
dispatching to it. Call `TryLease` again with the new player when the view changes; repeating
the same player does nothing. The lease ends at mission end, so lease again in the next mission.
Read a player's UI colour without changing the HUD with `PlayerColours.TryGetUiColour`.

Limits: only images that Vanilla's sprite update recolours change. Keeps, outposts, flags and
the other building icons have no colour variants, and some resource keys are identical in all
colours. The Arabic troop variants follow the leased player only for human multiplayer members;
otherwise they keep Vanilla's value for the local player. Map sprites, labels, selection and
control rights are unaffected. The [lease contract](../src/Presentation/UnitHud/UnitHudSpriteColours.cs)
describes ordering, replay and failure behavior.

## Identifying a Lord skin

Use the one-based player ID in the active mission or editor on the Unity main thread.
Skin and UI colour are separate lookups:

```csharp
if (LordSkins.TryGetForPlayer(playerId, out LordSkin skin))
{
    PlayerColours.TryGetUiColour(playerId, out int colour);
    // Select your own portrait using skin and the UI colour. Colour 0 means unavailable.
}
```

The skin lookup verifies the registered unit's identity and returns `Unknown` when
the Lord is absent, dead or has an unrecognized material. Callers that already have
the material of a Lord can use `LordSkins.TryGetFromMaterial` directly.

## Sharing action and HUD hooks

Use [the managed action/HUD contracts](API_CATALOG.md#managed-actions-and-hud-interception)
and [InterceptionExample](../examples/ThirdPartyMod/InterceptionExample.cs) when your
feature needs a site owned by these publishers. Add Pre only for a deliberate policy
or replacement; augment completed Vanilla UI in Post. Store invocation-private
information in Pre `State` for your matching Post/Accepted. A later veto still runs
Post; original HUD exceptions also run Post for cleanup and then propagate. Never
infer simulation success from managed completion. Guard mutable consumer settings
with an appropriate atomic snapshot if the original can be called on multiple
threads. Do not register a competing detour at the same site or compile APIShared
implementation sources into your mod.

These brokers require APIShared 0.6.0. Register once with a stable owner GUID and
owner-local ID, then activate callbacks through your own logical settings.
Successful Pre vetoes remain sticky; notification order is ascending order followed
by ordinal owner GUID and ID. Failed Pre changes are rolled back. State is private
to each registration, and registrations added during a call start on the next call.

### Respecting the Vanilla AutoTrade option

Before an automatic market action, call
`APIShared.Economy.AutoTrade.TryGetPermission(out bool allowed)` from APIShared
0.76.0. Act only when the call succeeds and `allowed` is true. A successful
false value is the confirmed Vanilla prohibition. An unavailable result can
mean loading is in progress, the game mode has no applicable setup option, or
the old save lacks a confirmed option. Read the permission at each action
instead of carrying it between missions. Keep it separate from manual trade
and from the thresholds and toggles for an individual good.

APIShared stores the confirmed option in a regular versioned save record and
uses the existing multiplayer record agreement when loading. A qualified
local Vanilla restart payload can supply the value for an older local save.
Without a confirmed value, APIShared leaves the native loader's behavior
intact. The Vanilla simulation still performs automatic trades and uses its
original permission check. The query installs no trade-command hook.

### Market UI actions

The market and shared extended-features actions use the same registration and
Pre/Post contract. Consumers need an APIShared release that exports these members;
the original brokers' 0.6.0 minimum does not include these additions.

| Operation | Managed method on `CrusaderDE.MainViewModel` |
| --- | --- |
| `MarketSelectGoods` | `ButtonNewTradeGoodsType(object)` |
| `MarketCycleGoods` | `ButtonCycleTradeGoodsType(object)` |
| `MarketBuySell` | `ButtonBuySell(object)` |
| `MarketChangeTradeType` | `ButtonNewTradeType(object)` |
| `ExtendedFeaturesAction` | `ButtonExtendedFeaturesFunction(object)` |

Every method returns `void`. `Instance` and `ViewModel` refer to the exact receiver;
`OriginalParameter` preserves its original object, including null, without parsing
or conversion. `Parameter` supplies the final object to Vanilla or the selected
replacement. Interpret button strings and current panel state in the consumer.
`ExtendedFeaturesAction` observes the whole shared extended-features method,
including calls outside the market. Consumers must establish market context themselves.
Keep receiver and panel references invocation-local.

`TryRegisterViewInputGuard` attaches a synchronous policy to a MainViewModel
site. Returning false or throwing rejects the input. The broker captures one
ordered guard list for the call and checks the original input before Pre. If the
call has Pre/Post observers and survives Pre, it also checks the final input
before the original or replacement. Early rejection runs no observers. Late
rejection is reported to Post as a veto. Nested view calls from a notification
still check their input. Guards must read state only and avoid issuing UI
commands. This API checks managed view input. Apply rules for direct commands
and simulation at their respective boundaries.

Register once during Unity startup. Registration installs only that requested
managed site, owned by APIShared for the process lifetime. With no notification
demand, the hook passes through to its original without creating event arguments.
No market settings, stock model, IDs or price/native hooks are installed by these
operations. The consumer owns activation, navigation and deterministic multiplayer
commands; managed completion does not prove that a trade was accepted.

For an owned action, assign `Replacement` in Pre instead of performing it during
the callback. It receives the final parameter after all Pre callbacks; a sticky
veto suppresses it and Vanilla. Failed callbacks roll back argument changes, and
last successful replacement assignment wins. Post receives the registration's own
State after normal completion, veto, or an original/replacement exception. Use
`WasReplaced` and `CompletionException` when cleaning up; `OriginalCompleted` is
false for a replacement. Exceptions from the original or replacement propagate
after Post and do not retry Vanilla. Nested notification calls retain original
passthrough. See the [compiled replacement example](../examples/ThirdPartyMod/InterceptionExample.cs).

### Custom goods in the native Market panel

Use `MarketSelections.TryRegister` after APIShared is ready on the Unity thread.
Register one callback per owner GUID and owner-local good ID. The callback
receives the fresh local player and building slot/GlobalId, the trade direction,
and a positive quantity. Keep the actual item identity, prices, storage,
multiplayer policy, and transaction in your mod.

Open the normal trade screen with a valid Vanilla anchor first, then call
`registration.TryBegin(viewModel, nativeAnchor, out lease)`. To enter from a
cycle control over an already visible anchor, call `TryBegin` directly. Use one
opening request and call this outside Presentation Pre/Post. A custom
replacement action may start a selection after its synchronous native opener.
The last successful `TryBegin` owns the panel. The anchor identifies the screen
and may be the same for two registered goods.

In your shared `GuiChecks` Post refresh, project custom images, quantity, prices
and commands while your lease reports Active. Pending waits up to 120 successful
GUI checks for the anchor on the same living local building selected at entry.
If an opener navigates to a different building, acquire a new lease once that
destination is selected. A reused building slot with a different GlobalId also
invalidates a pending selection.

The service observes stock navigation and validates active identity on demand,
when your code reads a lease or submits its command. Loss of the original
HUD, world, player, building or anchor retires the active lease on that
validation. The service holds weak references to the UI between checks. Close
the lease when hiding or detaching your own controls, and restore only controls
still holding your own values.

After a successful `TryBegin`, replace the stock buy and sell command bindings
before leaving the opening handler, including while Pending. Keep those
controls disabled until Active. Bind each custom command to the
`MarketSelectionLease` that produced it, including when reusing the same control
for a new selection. Capture that exact tag in the command and call its
`TrySubmit` for the custom request. A
rejected, pending, closed or stale tag must never forward to `ButtonBuySell`:
that stock command would purchase or sell the anchor. The regular
`MarketBuySell` Presentation event continues to govern ordinary Vanilla
requests. The tagged method performs no native buy/sell action or fallback.

`TrySubmit` revalidates the live UI identity immediately before delivery. The
owner callback runs synchronously on the Unity thread with no engine monitor
held by this service. Apply your usual transaction and state revalidation
inside the callback. Return false for a refused trade. Exceptions close the
failed lease and are reported with throttling. Your callback owns any rollback
of work it already performed. Nested tagged submissions are rejected. A stale
close or failed callback cannot release a newer selection.

See the [compiled registration and tagged command example](../examples/ThirdPartyMod/InterceptionExample.cs).

### Validating final command inputs

Use `GameActionEvents.TryRegisterWithFinalValidation` when a policy must verify
that the final payload still matches the original request after other mods' Pre
callbacks. The validator receives read-only original and final arguments and the
registration's own Pre State. Return false to veto. A Pre veto skips validation,
and the first validator rejection or exception skips Accepted and the original.
Keep validators free of side effects. Use Accepted for preparations that require
the final inputs to have passed all vetoes.

Nested commands from callbacks normally retain Vanilla passthrough. A validator
can declare specific command kinds that must be blocked during a notification.
APIShared copies this list at registration and applies it for the duration of the
active invocation. A blocked nested command returns zero with no notification.
An optional thread-safe, side-effect-free activation predicate affects the next
invocation and must avoid calling GameAction. A predicate exception is reported
and leaves the validator active.

GameAction Post runs on normal return or veto. An original exception propagates
without Post. A returned zero does not acknowledge recruitment failure.
Keep native creation reconciliation in your mod. RecruitmentRequestPolicy supplies
ceiling/reservation arithmetic, including the distinction between an untouched Ctrl
sentinel and an explicitly assigned amount. RecruitmentMaterialUi combines stock
display bypass predicates without changing native costs or other button gates.

For a custom HUD button action, assign Presentation Pre Replacement rather than
executing effects inside Pre. It runs once after all Pre callbacks with the final
parameter; a later veto suppresses both it and Vanilla. Presentation Post also runs
when the original or replacement throws. Check WasReplaced, CompletionException and
OriginalCompleted before augmenting UI, and use State for cleanup. Exceptions are
rethrown after Post; a partially executed replacement is not retried as Vanilla.

### Broker implementation and measurements

GameAction, Presentation, market query and sound brokers share one
[registry](../src/Core/Events/InterceptionEvent.cs). Without active registrations a
site calls its original before creating args. An observed call creates its public
Pre args, one Post args per Post registration, a rollback checkpoint per Pre callback
and private owner-State storage only after a successful Pre supplies non-null
State for its matching Post, Accepted or final validator. Null State needs no
owner array. Post factories are static and receive an explicit value-type context. Presentation sites
pass their receiver to an original delegate created once per site, so no caller
creates a closure or delegate per call. The registry's invocation is a stack-only
view returned by each Begin, not a heap object; a re-entrant original receives its
own view, and Accepted/Post completion is recorded on the per-call Pre args in the
byte that held their frozen flag. Public args are not pooled; observers may retain
them.

Bytes per observed call, measured by `BrokerAllocationTests` on the local 64-bit
.NET Framework 4.8.1 test host in Release: one registration, no-op callbacks and
original, 2000 warm-up calls, minimum of five samples of 20000 calls. Presentation
is the GuiChecks site shape; its 07089d1 value reproduces that site's original
closure in the fixture. "Public args" allocates only the objects listed above.

| Path, registration | 07089d1 | Closure-free callers | Public args |
| --- | ---: | ---: | ---: |
| GameAction, Post | 264 | 168 | 112 |
| GameAction, Pre | 176 | 144 | 88 |
| GameAction, Pre + Post | 328 | 232 | 176 |
| Market query, Post | 256 | 160 | 104 |
| Market query, Pre | 168 | 136 | 80 |
| Market query, Pre + Post | 312 | 216 | 160 |
| Presentation GuiChecks, Post | 376 | 184 | 128 |
| Presentation GuiChecks, Pre | 288 | 160 | 104 |
| Presentation GuiChecks, Pre + Post | 440 | 248 | 192 |

In those historical measurements, the remaining 56 bytes were the registry's
per-call invocation object. An IL test rejects closures, delegates, arrays and
boxing in the observed caller paths. Each additional Post registration adds its
Post args; that revision also allocated a filtered snapshot for mixed active and
dormant internal registrations.

Execution time was compared A/B on the same host against 07089d1, with the same
test entry points in both builds and the GuiChecks site closure reproduced in the
07089d1 probe: one registration, no-op callbacks, 5000 warm-up calls, the minimum of 41
samples of 10000 calls, eight alternating runs at raised process priority. Values are
the best run in ns per call; every run was faster after the change.

| Path, registration | 07089d1 | Closure-free callers |
| --- | ---: | ---: |
| GameAction, Post | 208.9 | 194.1 |
| GameAction, Pre + Post | 250.3 | 230.8 |
| Market query, Post | 173.0 | 156.6 |
| Market query, Pre + Post | 199.5 | 186.4 |
| Presentation GuiChecks, Post | 223.0 | 197.0 |
| Presentation GuiChecks, Pre + Post | 272.6 | 248.8 |

Timing is indicative and not asserted; the host also ran unrelated work (21 to 51%
CPU). Unity's Mono runtime and garbage collector and real callbacks are outside
these measurements; no FPS change is implied.

#### Stack-only invocation

Since the stack-only invocation (#9), the observed paths allocate exactly their
public args, and `BrokerAllocationTests` asserts that equality. Bytes per observed
call, same fixture and host as above, develop 8e3061f against the stack-only
invocation:

| Path, registration | 8e3061f | Stack-only invocation | Public args |
| --- | ---: | ---: | ---: |
| GameAction, Post | 176 | 120 | 120 |
| GameAction, Pre | 152 | 96 | 96 |
| GameAction, Pre + Post | 240 | 184 | 184 |
| Market query, Post | 160 | 104 | 104 |
| Market query, Pre | 136 | 80 | 80 |
| Market query, Pre + Post | 216 | 160 | 160 |
| Presentation GuiChecks, Post | 184 | 128 | 128 |
| Presentation GuiChecks, Pre | 160 | 104 | 104 |
| Presentation GuiChecks, Pre + Post | 248 | 192 | 192 |

The thread's current notification is held as a single snapshot reference, and the
notification loops run in registry code; the struct only checks and records the
phase, and Begin skips the State store when a Pre leaves State null. In development
probes on this host, a struct-typed thread-local slot cost about 60 ns more per
observed call and out-of-line struct entry points about 10 ns more, so neither is
used. Timing of the production GameAction entry
(`DispatchThrough`), one registration, no-op callbacks, 5000 warm-up calls, minimum
of 41 samples of 10000 calls, 24 runs per build in six alternating process pairs at
raised priority, ns per call:

| GameAction registration | 8e3061f min | Stack-only min | 8e3061f median | Stack-only median |
| --- | ---: | ---: | ---: | ---: |
| Post | 94.5 | 95.4 | 96.8 | 97.2 |
| Pre with State | 77.4 | 76.5 | 79.9 | 77.7 |
| Pre with State + Post + Accepted | 110.1 | 110.7 | 114.6 | 112.6 |

The differences are within the run-to-run spread of this shared host. Collections
that the .NET Framework triggered inside the timed loops are included; the cost of
the removed objects under Unity's Mono garbage collector is not measured.

#### Lazy private State storage

Each Begin returns a stack-only invocation view over the public event arguments. It allocates
its private owner-State array only when a successful Pre supplies non-null State
for a paired consumer. Failed Pre changes still roll back; null and non-null
states remain registration-private through final validation, Accepted and Post.
Later calls cannot change retained completion arguments.

The linked-source [Core regression](../tests/Core.Tests/InterceptionEventTests.cs)
compares one Pre-only registration with null and non-null paired State after 256
warm-up calls. In a bounded managed .NET 10 run of 4,096 calls, the original passed
9/10 tests, failing only the new null-state allocation assertion; the candidate
passed 10/10. The Pre-only control allocated 491,520 bytes in both variants. Null
paired State fell from 622,592 to 491,520 bytes; non-null paired State remained
622,592 bytes. A live one-owner `object[]` control allocated 131,072 bytes, matching
the 32 bytes saved per qualifying call on that host without assuming pointer size.

This measures the linked registry, not the three compiled production dispatch
paths. The new [BrokerAllocationTests](../tests/APISharedTests/BrokerAllocationTests.cs)
comparison for those paths has not run. The actual loaded CLR patch was not
independently qualified; Unity/Mono, GUI timing and FPS remain outside the result.
No execution-time improvement is claimed.

Deferring allocation can move an `OutOfMemoryException` from before Pre callbacks
to after a successful Pre. Storage allocation remains outside callback exception
isolation, so such a failure is not reported as a failing handler. No allocation
pressure or exhaustion-timing equivalence is claimed.

## Staged values and health

APIShared 0.28.0 adds shared `BeforeFixedValue` and opt-in `AfterFixedValue`
composition for numerical policies. The normal stage is the default; after-stage
factors also multiply a winning fixed value. Existing legacy APIs keep their
meaning, including the absolute coefficient in fear `SetMultiplier`. Read the
[numeric contract and economy APIs](VALUE_MODIFIERS.md) before mixing policies.

For maximum HP, register `HealthModifiers` after `LibraryLoaded` and enable
immutable contributions at synchronized mission boundaries. APIShared captures
the completed native basis and freezes each generation after one application.
Policies used in real multiplayer should opt into the shared repair ledger via
`HealthModifiers.TryEnableMultiplayerResync` during `LibraryLoaded`.
See [the health contract](HEALTH.md) for save migration, category ownership,
limits, linked siege towers and the [compiled example](../examples/ThirdPartyMod/HealthExample.cs).

For market prices use [MarketPriceModifiers](MARKET_PRICE_MODIFIERS.md) to compose
per-lot base prices across manual trade, AI, autotrade, HUD and valuation. Existing
low-level query veto totals remain distinct and compatible. ExtraFeatures' AI
exception now omits only its own factors, allowing other registered mods to work.

## Observing AI trade and recruitment

`AiMarketEvents` (0.62.0) owns the common native entries for purchase decisions,
recruitment and actual market buy/sell attempts. Register after LibraryLoaded
initialization and enable the initially disabled `AiMarketRegistration` logically.
Never install another hook at those entries. Paired callbacks use immutable value
contexts and an owner-private numeric token; nested calls retain independent tokens.
The original runs exactly once with unchanged arguments and return value even when
an observer fails. A failed Begin has no matching End; a successful Begin always
receives its paired End, including after logical disabling. Exceptions are isolated
and optionally reported through the registration's failure callback.

Callbacks execute synchronously on the native caller thread outside registry locks.
Keep them bounded and do not retain `ProfileRoot`: it is an immediate opaque native
address. `InvocationId` is local evidence, never a synchronized or persisted identity.
Observations describe attempts; the consumer must verify actual resource changes.
Use `CheckIntegrity()` at admission to detect overwritten shared entries, and
`SimulationAgreement` for any gameplay-changing interpretation. Registrations are
process-rooted; disabling does not remove executable hooks. Public declarations
document exact ordering and failure semantics.

## Sharing draw hooks

When your mod changes how units, animals, tiles, chevrons, tile colours or map draw-list
entries look, register with `APIShared.Presentation.PaintEvents` instead of hooking
`SpriteMapping.SetBodySprite` or the other draw methods yourself. Several mods then share
one hook per method, run in a declared order and resolve competing replacements through
claims instead of load order. Register once at startup; pass a sprite-file filter when you
only care about some files, and `null` when you must see every paint of the renderers you
track. Claim before replacing a result and give exact-identity art a lower order than theme
art. Keep your own hook only as the fallback when registration returns false (an older
APIShared, or a refused installation). Use `CallOriginalBodySprite` to restore a pooled
renderer's native frame. The broker is presentation only and does not resolve unit identity.
See [Shared paint sites](PAINT.md) and the [example](../examples/ThirdPartyMod/PaintExample.cs).
For per-lord building, wall, ground and unit graphics see [Lord graphic variants](LORD_GRAPHIC_VARIANTS.md).

## Sharing native market price queries

For reserve or quantity policies, see [AI market sell policies](AI_MARKET_SELL.md)
and the [consumer example](../examples/ThirdPartyMod/AiMarketSellExample.cs).
Register after LibraryLoaded, then enable the process-held registration on every
peer using the synchronized host setting. Safety-only registrations stay native.

Register APIShared.Economy.MarketPriceEvents after APIShared's LibraryLoaded
initialization, on the startup publisher thread. Inspect TryRegister's failure
reason; calls before initialization can be retried, while unknown native images or
occupied entries fail closed. Keep callbacks rooted for the process lifetime.
See the [query contract](API_CATALOG.md#native-market-price-queries) and
[native ownership](NATIVE_COMPATIBILITY.md#ownership-and-validation).

Validate player/goods/amount arguments before indexing your own data;
HasNativeManager only indicates a nonzero manager pointer. To replace a total,
set ReplacementTotal and SkipOriginalFunction together. Assigning the total alone
does not veto the helper. Post observes the final query result, not a completed
trade. Returning zero does not cancel the surrounding transaction. Policies must
cover AI planning, execution and ally valuations consistently on all multiplayer
peers. CalculateTradeTotal preserves Vanilla's signed division before unchecked
multiplication. Do not install a competing detour at either shared query entry.

For per-setting price explanations, create a typed request with
`MarketPriceModifiers.CreateStatusQuery` and pass it to
`APIShared.Modifiers.ValueModifiers.TryGetStatus`. The immutable result includes
the cached shared/AI base-price projection, the current shared-table observation
with its comparison value, ordered contributions and applied bounds. Keep
formatting and localization in the consumer. See the
[status, thread and lifetime contract](MARKET_PRICE_MODIFIERS.md#read-only-composition-status).

## Ordering units taken from AI groups

`GameTribeManagerAPI.IssueMoveHereCommand` and Vanilla's other group moves silently skip a member
that still carries the AI's group-move exclusion mark. The AI sets it for its own next group
order; regrouping keeps it. If your mod moves units out of an AI group (or orders a unit without a
group) and then gives a group move, clear the mark of exactly those units right before the call with
`APIShared.Commands.GroupMoveExclusion` (not in APIShared packages up to 0.38.0; check the package
you require):

```csharp
using APIShared.Commands;

// Simulation thread, in a context every multiplayer peer executes alike.
GroupMoveExclusion.TryClear(unitId, out bool wasMarked);
GameTribeManagerAPI.Instance.IssueMoveHereCommand(ownTribe, x, y, false, 1, TribeMoveType.DefaultInSync);
```

- The mark is simulation state. Call only in a native simulation tick callback or a tick-synchronous
  Chore that runs on every peer, never from local input, UI or a network thread.
- Clear only units you order yourself. When you repeat an order of the AI on the AI's own group,
  keep the marks: they are the AI's current member selection.
- `TryClear` returns false without a write when `IsAvailable` is false (another CrusaderDE.dll or
  unit layout; see `UnavailabilityReason`), the ID does not resolve or the unit fails
  `UnitAccess.IsReallyAlive`. A true result only means the mark is 0; the move can still skip the
  unit for its own admission rules.

The native contract is in [UpdateToNewDLL](../UpdateToNewDLL.md#group-move-exclusion-mark).

## Shared troop variant identities

Use `ModApiClient.UnitIdentities` for owner-local identity on an exact native
carrier, instead of private cross-mod identity readers. The service retains native
pending-recruitment evidence and separates live simulation queries from immutable
presentation snapshots. It creates no troop, purchase, native type or art. See
[the identity guide](UNIT_IDENTITIES.md) and the
[compiled example](../examples/ThirdPartyMod/UnitIdentityExample.cs) for mutation
context, world lifetime, save preservation and multiplayer limits. If a purchase
determines the exact unit slot, check identity capacity before invoking the
[consumer-owned acquisition](UNIT_IDENTITIES.md#check-identity-capacity-before-a-purchase).

## Native-wallet virtual-good transactions

Use `ModApiClient.GoodsWallet` with an owner-matching `CustomGoodsClient` for a
checked direct-gold and virtual-stock exchange. Price, control authorization,
engine context and save/peer coordination remain consumer responsibilities. See
[wallet usage, atomicity and persistence](GOODS_WALLET.md).

## Reacting to created and recruited units

Use `APIShared.Units.UnitSettledEvents` when your mod changes or records a unit once it
exists in its final type: health or speed multipliers, upkeep registration, stable
links. It is not in APIShared packages up to 0.9.1; check the package you require.
Register once during startup with your plugin GUID, a stable ID and an optional
order, on every multiplayer peer and before a mission starts. Keep the callback
registered for the process lifetime and return early while your feature is off.

Filter on `Cause`, `PlayerId` and `UnitType` in the callback. Recruits arrive as
`MercenaryOutpost` or `EuropeanBarracks` with the peasant in `PreviousUnitType`;
units made by the game's spawn function arrive as `Created`. A unit with two
triggers can be reported twice, so key state that must not double by `GlobalId`
together with the unit ID. Callbacks run inside the simulation tick: change only
simulation state, deterministically, and do not log per unit, touch Unity/Noesis or
decide by local player there. Post presentation work with `Network.TryPostPresentation`
or your own queue.

Only triggers raised after the first registration in the process are observed.
Recruits whose purchase preceded a save are not reported after loading it, and restored
units only if the game recreates them through its spawn function (not verified). Scan
existing units at mission start and after a save load (for example from the
mission lifecycle Start notification) and make that scan and the settled path
idempotent. `DroppedUnits` and `CallbackFailures` are diagnostic counters. The exact
settle and drop rules are documented at the
[declaration](../src/Units/Settled/UnitSettledEvents.cs); the
[example](../examples/ThirdPartyMod/UnitSettledExample.cs) scales recruited troops' health.

### Settlement implementation and measurements

One tracker owns a queue of triggers in raise order. SE unit events read the slot
once (owner, GlobalId, type) and queue a value under a short lock. SE `OnTick` reads
one volatile count and returns while nothing waits; otherwise each waiting slot is read
again and settled values are delivered after the lock is released, against an
immutable registration snapshot. SE map unload, map load and save load (Pre) discard
the queue because its unit IDs belong to the previous world. A Vanilla recruit keeps
its peasant slot, owner and GlobalId: the native recruitment state runs for about 33
unit updates, passes a transient non-alive state and then initializes the requested
type in the same slot (native audit of the supported CrusaderDE image).

An installed-game self-test of a consumer mod (game 2.8.2, SE 2.14.1, four runs) used
the same rule: barracks and mercenary recruits changed type 35 simulation ticks after
`OnUnitTransition`, and units made by the spawn function were alive with a GlobalId
after 1 or 2 ticks. That run exercised the consumer's implementation, not this
service; in-game checks of this service, worker and disband transitions, save loads
and multiplayer are still pending.

Core.Tests (.NET 10) and the installed-assembly suite (.NET Framework 4.8.1) measure
zero allocated bytes after warm-up for idle ticks with registrations, for ticks with
32 or 64 waiting units, and for queueing, settling and delivering 32 units to three or
four registrations. On the local .NET Framework Release test build, an idle tick took
3 to 6 ns including the measurement delegate, a waiting unit 30 to 36 ns per tick, and
a queued, settled and delivered unit 108 to 114 ns with four registrations. IL tests
check the compiled SE entry points and the tick guard for heap allocation. The
fixtures use a fake slot reader, not Mono, the native unit array or consumer
callbacks; they are not an FPS measurement.

## Weighted Assassin reconstruction

The owner registered through `AssassinPathAPI.RegisterWeightedBuilder` controls its
process-wide reconstruction policy with `SetWeightedReconstructionEnabled`.
The existing `(ownerGuid, enabled)` overload retains its building-endpoint
relaxation and raw-IsWall test. The additive
`(ownerGuid, enabled, ignoreGoodsyardWallFlag)` overload corrects stockpile
eligibility with `ignoreGoodsyardWallFlag: true`.

Only after ordinary native connection checks fail, at least one endpoint must
have IsWall without GoodsyardRelated. A stockpile alone cannot authorize climbing
onto another structure; an actual wall at the other endpoint remains sufficient.
Ordinary movement through stockpiles and building entrances is unchanged. The
weighted search must apply the same rule; the setting does not rewrite an already
published unit route. Apply identical
policy on every multiplayer peer. Disabling weighted reconstruction clears the
correction; the existing two-argument call also restores its raw-IsWall default.
Independent direct-gatehouse activation preserves this choice. Policy publication
changes aligned data only; the process-owned native hooks remain installed.

## Assassin obstacle completion

Assassin obstacle control uses `AssassinAttackControlAPI.RegisterGuard(ownerGuid, callback)`
for idle-only completion, or its overload with `AssassinObstacleCompletionMode.NativeRetarget`
to run Vanilla's existing objective-based target selection after a veto. The synchronous callback
receives a one-based unit game ID on the native simulation thread and must not issue commands.
One owner holds the permanent hook; consumers implement their own logical activation predicate.
Native selection can fail or select another vetoed obstacle; it does not guarantee a successful route.
Obstacle completion does not expose consumer-defined alternative traversal search
and requires no command-engine mod.

## Gate access contributions

Use `GateAccessRules.TryRegister` for additional gate access exceptions and
`Invalidate` after synchronized data changes. Registration performs no world work.
Follow the [gate routing guide](GATE_ROUTING.md); a routing provider is required.

## Enemy-unit building proximity and Peace Time

Requires APIShared 0.25.0 or later.

Register owner-bound `EnemyProximityPolicies` callbacks after native initialization.
Use Override for general category radii and Limit for reductions; valid vetoes
always prevail. Resolve your own settings sentinels before contributing a radius.
For a peace-only rule, check the availability result as well as the active value
of `PeaceTimeState.TryGetActive`. No extra tick subscription is needed.
See [enemy proximity](ENEMY_PROXIMITY.md) for ordering, standalone collaboration,
thread/lifetime, native fallback and multiplayer requirements.

## Plague standing-height policies

Requires APIShared 0.14.0 or later (`TryGetPlagueHeightPolicy`: 0.24.0 or later).

`ApiShared.ForMod(yourGuid).TryGetPlagueHeight(...)` acquires the optional
`IPlagueHeightCapability` after native readiness. Acquisition alone changes nothing.
Call `TrySetPolicy(active, categories, maximumHeightDifference, out diagnostic)` on
the main thread before or after simulation. Consumers own mission authorization,
host settings and identical configuration on multiplayer peers. No callbacks or
additional event transport are involved; existing Script Extender projectile-damage
Pre/Post events retain their original meaning and ordering.

Categories are `Walls`, `Gates`, `Towers`, `Keeps` or combinations. Tolerance is an
inclusive integer difference of standing planes, 0..65534 native height units;
the cloud's visual +20 offset is excluded. The range is the 16-bit packed native
policy contract, not a gameplay recommendation. Unit-type immunity, damage tiers,
apothecary resistance, treatment, lifetime and cadence remain native.

Repeated acquisition with one GUID shares that owner's policy. Owners start inactive.
Active policies are unioned, with the largest requested tolerance per category;
ordinary ground uses the largest active tolerance. Disabling one owner cannot veto
another. No active categories restores the complete original paths. Invalid input
leaves the previous snapshot unchanged. Unknown native/backend contracts make only
this capability unavailable with a diagnostic. Hooks and registrations persist until
process exit; never dispose or patch executable code to toggle these rules.

`TryGetPlagueHeightPolicy(out policy, out diagnostic)` reads the effective policy of all owners,
the one the native damage path applies, without acquiring or changing an owner. It is
allocation-free and safe on any thread, for example on the simulation thread of a mod that
predicts where clouds would damage units. `PlagueHeightPolicy` reports the tolerance per
category (-1 when no owner enables it) and `GroundTolerance`; `IsActive` false means the
complete Vanilla path. When the service is unavailable the call returns false with an inactive
policy, which also means Vanilla.

Building identity takes precedence over wall flags. Low/high walls and stairs,
walkable gates, defensive towers and keep platforms can be controlled separately;
mobile siege towers are excluded. Unrecognized elevated surfaces keep Vanilla
exclusions. Destroyed platforms are reevaluated from the current tile/building data.
See [the independent example](../examples/ThirdPartyMod/PlagueHeightExample.cs).

Native implementation and validation: [update contract](../UpdateToNewDLL.md#plague-standing-heights).
The executed fixtures cover original/modified paths, all category combinations,
multiple owners, heights, full native damage semantics and ABI preservation. These
checks do not replace in-game rendering, save roundtrips or a real multiplayer run.

## Rounded fear popularity

The 0.10.0 development API provides `APIShared.Economy.FearPopularity` for absolute,
fractional popularity coefficients per signed fear level. After native initialization,
call `TryRegister` with your own plugin GUID and stable local ID, retain the handle,
and inspect the returned diagnostic. SE compatibility is determined from the installed
module's actual coefficient-to-resource data flow, without an SE version or file-hash
allowlist. The separate native game ABI remains bound to its audited fingerprint.
No consumer native hook or SE stack manipulation is needed.

`handle.SetMultiplier(1.1m)` computes `round(level * 1.1)` in whole report points,
with midpoint ties away from zero, then converts to the engine's 25 units per report
point. Thus level 5 produces 6 points and level -5 produces -6. The calculation runs
at every validated SE fear multiplication, before the worst-source decision, event
penalties and final native clamp. Reports and preview panels use the same arithmetic.
Fear level, productivity and combat remain unchanged.

Registration starts inactive. Set null at your mission end or when disabled; do not
unhook or unregister. Among active registrations, the last in ascending order, ordinal
owner GUID and local ID wins. `SetMultiplier` is thread-safe; synchronized settings,
mode permissions and activation boundaries remain the consumer's responsibility.
When no registration applies to the current level, original SE multiplication, including other mods'
integer coefficients, remains intact. Overflow preserves the SE simulation contribution
and logs once; the report's existing error boundary preserves its original display.
Use sensible bounds in the consumer. The API accepts decimal coefficients; UI ranges
and step sizes belong to the consumer.

`handle.SetLevelContributions(IReadOnlyDictionary<int, int>)` (APIShared 0.15.0 or later) accepts
absolute whole report points for exact signed input levels. For example,
`{ [-1] = -2, [-2] = -4, [-3] = -6, [-4] = -8, [-5] = -10 }` doubles the Vanilla
negative contributions while leaving positive levels to earlier registrations or SE.
Output signs do not select the side: the key always names the original fear level.
Zero-valued contributions are active overrides; key zero is rejected so the neutral
level stays neutral. Other Int32 keys are allowed even though Vanilla produces -5..5.
The caller's map is copied; any invalid key, duplicate entry or overflowing points*25
conversion throws before publication and preserves the preceding configuration.
Null or an empty map disables the handle. Each setter replaces that handle's entire
configuration: a table never retains a previous multiplier or old table keys.
Among registrations the last applicable one wins separately for each level, using
the same order/GUID/ID ordering as uniform coefficients. A later uniform coefficient
covers every level; a later sparse table changes only its listed levels. The
published snapshot is immutable and read without locks or per-calculation allocations.
Simulation and the report correction share it. Existing multiplier callers retain
their rounding, overflow and logical-disable behavior; no new native or managed hook
is installed for tables.

### Human and AI contributions

Requires APIShared 0.16.0 or later.

`Economy.PopularityOverrides.TryRegister(ownerGuid, registrationId,
out handle, out diagnostic, order)` creates an inactive ordinary-source policy.
Call `handle.SetContributions(IReadOnlyDictionary<PopularitySource,
PopularityOverrideValues>)` at synchronized mission boundaries. The enum names the
SE parameters for rations, food variety, crowding, taxes, religion, ale and fairs.
`new PopularityOverrideValues(humanPoints, aiPoints)` contains independent nullable
whole report points: null leaves that player type untouched; zero is an explicit
contribution. Human covers every human participant; AI includes allied and enemy
AI lords. Invalid, empty or unresolved player slots receive no targeted policy.

Fear handles add `SetTargetedLevelContributions(IReadOnlyDictionary<int,
PopularityOverrideValues>)`. This distinct name preserves unambiguous legacy null
calls. Every fear setter replaces the complete configuration of its handle. Old
uniform multipliers and fixed level tables retain binary/source compatibility,
rounding, ordering, overflow and availability semantics. Mixed registrations select
the last non-null applicable value separately for each source, player type and
fear input level. Missing values reveal earlier policies and then the effective SE
global value, including foreign stack overrides. No global stack swaps are used.

Setters defensively copy and validate all keys and checked points*25 conversions
before publication. Invalid updates throw without changing active configuration.
Null or empty tables deactivate; unknown source enum values and fear key zero are
rejected. Handles remain owner-bound until process exit. Register after native
initialization, check diagnostics and keep synchronized settings, host authority
and mission activation in the consumer. Setters are thread-safe and may run on
any thread; no user callbacks execute under registry locks.

One immutable role/source/fear snapshot is captured per successful calculation
from the same R15 player ID used to resolve its resources. Eligibility follows
the audited native keep/keep-door gate, then the public SE `IsAIPlayer` query.
The permanent adapter validates resource and source-read provenance before editing
the actual installed SE method. Unsupported player flows disable new policies
with diagnostics while preserving the independent legacy fear adapter. Component
arithmetic, strongest penalty, religion bookkeeping, events and final clamping
remain in the original method. Reports and previews select the viewed player's
same policy; no native pointers escape the capture. There are no new locks,
allocations or roster searches in calculation reads. Gameplay and Mono rendering
still require in-game acceptance after the installed-method and behavior fixtures.

See the [compiled example](../examples/ThirdPartyMod/PopularityExample.cs).
The pure popularity tests cover rounding, ownership and matching display deltas;
installed-assembly tests validate and generate the actual edited SE callback and reject
partial/double edits. Equivalent one-site/multiple-site calculations, reordered operands,
local encodings, harmless NOPs and renamed compiler carriers are accepted. Incorrect input
fields, player pointers, signedness/storage widths and changed arithmetic are rejected.
Unsupported exception-region or escaped-reference flows fail with a diagnostic rather
than claiming compatibility. The analysis runs once at startup, not on simulation ticks.
Tests do not execute native game memory or prove in-game Mono,
editor, save/load or real multiplayer acceptance. The adapter is permanent and statically
rooted; startup component destruction never removes it.

## Situational sound rules

Requires APIShared 0.8.0 or later. Register through `SoundEvents` after managed
startup, retain the handle and use `SetEnabled` for live settings. Filter context
before changing a request; preload clips outside playback callbacks. If your rule
needs only some named situations or sources, pass a `SoundSourceSelection` to
`TryRegister` so the other soldier sounds stay native ([source selections](AUDIO.md#source-selections)).
See the [audio integration guide](AUDIO.md#situational-sound-rules).
Filter ordinary nonfatal vocals with the [melee](AUDIO.md#melee-pain-playback)
and [projectile](AUDIO.md#projectile-pain-playback) playback situations.

### Consumer filters, repeat limits and other sound policies

Unit-type/source filters, evidence checks, repeat limits and local profiles use the
same Pre/Post events. See [policy examples and boundaries](AUDIO.md#consumer-filters-repeat-limits-and-other-sound-policies).

### Exact-unit sound cues

For a cue that depends on one unit (for example a converted unit's kill sound), use
`SoundSourceEvents` rather than a detour of the positional wrapper: its args carry the
acting unit's game ID and GlobalId, the killed victim for melee kill cues, and
`TryReplaceSound`. See [exact-unit cue replacement](AUDIO.md#exact-unit-cue-replacement).

### Unit speech replacement

Use the separate `APIShared.Audio.UnitVoiceEvents` for troop/civilian voices,
recruitment and special actions. Register on any thread, retain the process-owned
handle and prepare private mod/map resources outside callbacks. Owned audio
decoders can instead prepare process-scoped PCM16 memory without a resource index;
see the guide for the synchronous copy and deferred completion contract. Pre/Post run on
Unity. Source/player/bank/situation selections filter each registration; request
gain remains separate from game speech-volume controls. Inspect availability
and nullable source evidence before applying a policy. See the authoritative
[unit-voice guide](AUDIO.md#unit-voices) and
[consumer example](../examples/ThirdPartyMod/UnitVoiceExample.cs).

## General in-game tooltip extensions

Use `APIShared.Presentation.TooltipPresentation.TryRegisterText` for literal strings,
or `TryRegisterContent` for immutable text/image segments. Registration is owner-bound
and Unity-thread-only. The [tooltip guide](TOOLTIPS.md) defines targets, semantic
placements, ordering, inactive contexts, lifetime and migration. The
[standalone example](../examples/ThirdPartyMod/TooltipExample.cs) demonstrates both paths.

## Reading effective placement arguments

Script Extender placement and adjacency Post notifications carry the original inputs.
To observe the arguments that Pre subscribers actually supplied, read
`APIShared.Buildings.PlacementValidation.TryGetPlacement` or `TryGetAdjacency` inside
the corresponding Extender Post callback, passing the event argument received there.
During the original placement validator, a nested adjacency callback can also use
`TryGetActivePlacement` to read the innermost placement call's effective arguments.

The methods return a value copy scoped to that call and thread. Treat a false
return as unavailable, including for a changed Extender implementation. Extender
event arguments may be reused after delivery, so keep the snapshot if you need to
record the values. The effective inputs do not establish that a building spawned.

## Building tooltip text

APIShared 0.9.0 provides `APIShared.Presentation.BuildingTooltipPresentation`.
On the Unity startup thread, register your own plugin GUID, a stable contribution
ID and a provider returning `IReadOnlyList<BuildingTooltipLine>`. Check the returned
boolean and diagnostic. A line contains immutable `BuildingTooltipText` segments
with independently selectable ARGB foreground colours; localize text in your mod.
The service owns wrapping, inherited game text direction and the two shared hosts.
Do not patch their layout or replace Vanilla hover controls.

The provider receives the Vanilla structure identifier (not mapper ID), Compact
or Detailed variant and `IsSymbolHover`. Identifier zero means that no building
tooltip is active: retire selection state if necessary; returned rows are not
displayed in that case. It runs synchronously after completed
BuildingRollover/GuiChecks operations on the confirmed Unity main thread. Return
null or an empty collection when inactive or irrelevant. State, counters, native
reads and gameplay authorization remain yours. Empty text consumes no space.
Providers are retained until process exit; there is no unregister or hook teardown.
Callbacks run outside registry locks; registrations made from a callback take
effect on the next update. Failures discard that provider's entire current result
and report once; other providers continue, and subsequent calls can recover.

Rows are ordered top-to-bottom by ascending optional `order` (default 0), then
ordinal owner GUID and contribution ID. Higher values sit closer to Vanilla's
cost line. Identical owner/ID pairs are rejected. Cache immutable results when
possible. Never call the HUD update recursively or retain a HUD instance.
Numeric fragments in RTL languages should use directional isolates when needed.
Vanilla's compact cost anchor is preserved as contributions grow upwards; the
detailed tooltip expands its existing background. Additional text has no custom
background, buttons or markup. This does not arbitrate arbitrary third-party XAML
replacements of the original tooltip.

See [BuildingTooltipExample](../examples/ThirdPartyMod/BuildingTooltipExample.cs)
for a foreign-plugin registration independent of the maintainer's mod pack.

### Implementation and measurement limits

The dormant publisher guard is allocation-free; unchanged
contexts and collected row snapshots are reused. Provider callbacks still run
when registered so dynamic activation is not incorrectly cached. Layout size
notifications invalidate cached width; geometry and VM work resume on the next
Unity post publication. The pure Core.Tests fixtures measure zero steady-state
collection allocations with empty or cached immutable providers after warm-up on
.NET 10. They do not include Mono/Noesis rendering, consumer callbacks or native
reads, and are not an FPS benchmark.

Initialization validates the six HUD_Main selection fields as before and compiles
one typed field read for each, so the GuiChecks and BuildingRollover Post reads them
without reflection or boxing: 96 bytes per update at 07089d1, 0 after, measured by
`BuildingTooltipHudFieldTests` on the .NET Framework 4.8.1 test host against the
installed game assembly. In the broker A/B timing run the six reads and selection rule
took 29.5 ns instead of 284.8 ns per update (best of eight runs; every run faster).
Providers are still collected before the no-building return, since they may retire
selection state there.

## Multiplayer map lookup and lobby system hints

These runtime APIs are in APIShared.dll and require game references. They are
independent of the Content assembly's map/Trail container reader. Check each
service's `IsAvailable` after LibraryLoaded before enabling a dependent feature.
Registrations can be queued earlier; their success alone does not prove availability.
Register once with your own mod GUID and a stable owner-local ID. Providers,
observers and rules remain registered until process exit; return null or false
while inactive. No hook teardown or unregister is exposed.

`APIShared.Maps.MultiplayerMapLookup.TryRegisterProvider(owner, id, callback, out diagnostic)`
receives an immutable `MultiplayerMapLookupRequest` containing `FileName` and `Crc`.
Return a borrowed `FileHeader` only for the current verified content context, with
matching name/CRC and a nonempty local path. Keep the supplied header valid while
that context can be queried; do not mutate a header while another caller uses it.
The service changes no global catalog and performs no file or package validation.
The provider retains active-lobby identity, mission selection, content integrity,
multiplayer authority and activation policy. CRC matching alone is insufficient
proof of package integrity. Comparison preserves Vanilla's name/CRC conventions.

Callbacks execute synchronously on the validated Unity thread, in ordinal owner/ID
order and outside registration locks. Other threads and recursive queries use the
original lookup. With no claim, Vanilla runs once, with unchanged exception behavior.
Distinct claimed header instances produce `Conflict` and a null header instead of
choosing by registration order; the same header instance can be shared. Invalid
proposals and callback failures are logged and isolated. Result observers registered
through `TryRegisterObserver` receive `Vanilla`, `Resolved` or `Conflict`, the query,
a borrowed header (possibly null) and a technical diagnostic. There is no replay.
Registrations added during a query participate in the next query.

Use `APIShared.Lobby.LobbyChatPresentation.TryRegisterSystemMessageRule(owner, id,
rule, out diagnostic)` for recognizable local lobby hints. The predicate receives
immutable name, text and original system classification; return true to OR the
system-message flag. That retains the hint when ordinary chat is muted. It does
not send a message, change its text or render it twice. Existing system messages
remain system messages; unrelated chat retains Vanilla behavior. Rules have the
same thread, ordering, error isolation and permanent-lifetime contract. Message
text and display name are not authenticated gameplay authority.

Vanilla truncates each displayed lobby message at 300 characters. Consumers must
split longer support reports before sending them and prevent receive/send loops.

### Local lobby system messages

For an informational hint such as a completed Workshop update, call
`APIShared.Lobby.LobbyLaunchStatus.TryShowLocalSystemMessage(lobbyId, localizedText)`
on the Unity thread with the Steam lobby ID that the hint belongs to. This renders
one local system line even when ordinary chat is muted. It uses the normal chat
notification and leaves the player's chat visibility alone. It returns `false`
when called outside the specified active Steam lobby, during a mission, before the
renderer is available, from another thread, or with empty or oversized text.
Each line must fit Vanilla's 300-character limit. The caller decides when to
show a line and what to log.

### Lobby launch status

`APIShared.Lobby.LobbyLaunchStatus` explains why a multiplayer lobby cannot start yet.
For blocking Ready/Start and prepared multiplayer-save admission, `LobbyLaunchGuards` supplies a context whose
`RequiresPeerAgreement` distinguishes the exact Vanilla local Play/Coop branches
from fresh network lobbies. The additive `PreparedSave` snapshot identifies an
SDK-owned selected-save attempt; it is null for ordinary buttons. Typed readiness
registrations may return `Waiting` while peer data arrives, or `Rejected` for an
invalid attempt. Existing string registrations retain their rejection behavior.
See [prepared-save lifetime](SAVE_DATA.md#prepared-multiplayer-save-lifetime).

`LobbyActionEvents.TryRegisterObserver` observes commands through the same permanent
button hook. Register on Unity with your own owner GUID and stable ID. Notifications
contain the lobby, command, Ready before/after, and whether the existing original
hook chain was invoked. They do not prove physical user input or a successful game
start. To preserve manual Unready, mark your own synchronous automatic command,
then stop its intent on an observed `Ready` true-to-false transition outside that
scope. Settings/map resets are not button notifications. Observer exceptions are
isolated; nested observer commands execute normally without recursive observation.

Prepared saves run the same guards after settings and
fingerprint validation at host release, client acknowledgement and final start;
their `HostLoadGame` context has a null lobby receiver, and only a freshly validated
solo-host roster bypasses peer agreement. In-game MP flags are not lobby evidence. See the
[launch-guard contract](WORKER_PRODUCTION_BONUS.md#mission-and-multiplayer-responsibility).
Mods that enforce their own Ready/Start checks register a provider with
`TryRegisterProvider(owner, id, provider, out diagnostic)`. The provider receives a
`LobbyLaunchStatusQuery` (lobby ID, host role and the Vanilla view, valid only during
the call) and returns the current `LobbyLaunchStatusItem` entries: localized `Text`,
`Kind`, a log-only `Detail` and a `Scope` for lobby members. Use `Loading` for expected transitional states, such as
a joining player still loading the selected mission; use `Blocking` for conditions
that require action; use `Waiting` for an obvious open-ended wait, such as a missing
second player, which is never announced but suppresses the "ready" message while it
lasts. Call `RequestRefresh()` from any thread when a provider input
changes, and `ReportAttempt(owner, operation, item)` right after rejecting a
Ready/Start command on Unity. The service explains the status. The consumer owns enforcement.

The host sends the shared summary. On a lobby member, use `LobbyLaunchStatusScope.Lobby`
for a condition only that member can detect, such as a missing file. APIShared relays
the short reason to the host. `Local` reasons remain private, with local chat hints
available outside Coop. Use the shared provider for new start phases and issues.
Return the current phase, refresh when it changes and supply the full diagnostic in
`Detail`. Keep the provider free of start commands and checks that mutate game state.

Providers run synchronously on the Unity thread in ordinal owner/ID order, only in
an active Steam multiplayer lobby outside a mission; failures are isolated and
logged. The host combines loading reasons into one chat line after 1.5 seconds.
Changes to the reasons during an ongoing wait stay in the log. An actionable block
can produce one additional summary, such as when a consumer's timeout expires.
A rejected start (or Coop ready) whose reason is not yet part of the shown summary
is answered with one new summary.
The shared line is at most 280 characters. Coop opens the normal system chat for the
summary and skips the follow-up "ready" line. `IsAnnouncement` recognizes the shared
system marker. Status text conveys no gameplay authority.

## End-screen presentation

`APIShared.Presentation.MissionOverEvents` coordinates three managed boundaries:
`HUD_MissionOver.ButtonClicked`, `GameData.Scenarios.setGameOverState`, and only
`OST_MP_GAME_OVER` entries of `OnScreenText.addOSTEntry`. This is presentation,
not an authoritative defeat or mission lifecycle signal. Use the existing defeat
and lifecycle services for those purposes.

Register on Unity startup with an owner GUID and unique ID per operation. Hooks
are installed on first demand and retained for the process lifetime. Without
observers the original path remains unchanged. Callbacks run synchronously on the
caller thread, outside registration locks, ordered by order/owner/ID. UI dispatch
is the consumer's responsibility. There is no replay. Calls nested inside
notifications bypass notifications.

Pre may change `Result` for state/text, set private `State`, veto, or select button
deferral. All other inputs remain unchanged. A failing Pre rolls back its own
changes; successful vetoes are sticky. Accepted runs after all Pre only without
veto; Post receives immutable original/final inputs, owner-private State, veto,
deferral, synchronous completion and error information. Callback failures are
isolated.

For a preview close, veto the button original in Pre and close the owned preview
in the matching Post after checking its generation. This also suppresses any
selected lobby deferral regardless of registration order. Do not call the actual
game-over state method to open a preview. Accepted positive state transitions let
a preview revoke ownership before Vanilla reuses the view.

`DeferOriginal(handler, isCurrent)` is available only for buttons. Supply a
side-effect-free guard covering both session and HUD identity/generation. The
last successful Pre selection wins. Its handler receives a continuation that may
be retained. `TryInvoke()` runs only on the original caller thread, consumes an
invalid context, and never retries an original, including one that throws. A
wrong-thread attempt returns false without consuming it. Guard failures reject
execution; handler failures attempt the guarded continuation once. Original
exceptions propagate. Post completes when dispatch returns; it does not promise
that a retained continuation has run. Consumers must guard their own delayed
side effects as well as the continuation. Replaced views must never be restored
from a stale preview snapshot.

The service does not select a mod, decide who won, change player identity, grant
spectator rights, return to a lobby or read consumer settings. Existing mods that
do not register remain on their existing paths; consumers using this addition
must require the APIShared package that supplies it.

## Shared minimap and singleplayer timing

Use `RadarPresentation.TryRegister` during native readiness on Unity. Give each
request your mod GUID and one stable local ID. Set the interval in real
milliseconds using the returned process-lifetime registration. Zero withdraws
the request. The shortest active request applies, and the renderer redraws
promptly for changes to the view, layout or map. Set `acceleratedOnly` to apply
a request only while the shared high-rate clock is active. Failed registration
returns a diagnostic.

Call `registration.SetProjectionObservation(true)` while a consumer needs
projection samples. On Unity, `RadarPresentation.TryGetDisplayedProjection` returns the sequence,
pixel width and five tile samples for the image that reached the texture.
The upper and lower even rows are `width / 4 & ~1` and
`width * 3 / 4 & ~1`. Their two X samples are `width / 8 * 2 + 1` and
`width * 3 / 8 * 2 + 1`. The middle sample uses X `width / 4 * 2` and row
`width / 2 | 1`. Cache derived projection by sequence. The service records
the samples after the native call completes and associates them with the pixels
while the worker still owns the picture buffer. The Unity-side image copy
stays available through upload, including a deferred upload.

Use `SinglePlayerTickScheduling.TryRegister` in plugin Awake before the game
creates its Director worker. A single owner holds the registration for the
process. Configure clock credit, the backlog in real milliseconds, picture
buffer draining and optional yielding after a 50 ms Unity update gap. Set game speed through the existing
game or Script Extender controls. The policy applies only to a running
singleplayer game above 90.5 ticks per second. During a save check the
service closes tick admission and clears queued requests under the same gate
used by the worker. Vanilla still decides whether the engine has reached a
safe save point. Full visible-map export, PlayState delivery and HUD calls
remain in the tick path.

## Shared render and pause-menu presentation

Requires APIShared 0.18.0 or later. These are opt-in services; consumers need no
knowledge of one another.

`VisibleMapRenderEvents.TryRegister(owner, id, before, finallyCallback, out registration,
out reason, order)` installs the shared visible-map entry only after APIShared's
native-library initialization. Registrations start disabled. `SetEnabled` changes
native demand data; executable hooks remain installed. With no enabled observer,
the native guard jumps straight to the original trampoline without a CLR transition.
Callbacks run synchronously on the native render caller thread, ordered by order,
owner and ID; no UI dispatch, replay or cancellation occurs. The visible bounds and zoom are immutable; the borrowed native map pointer
stays internal. All six original native inputs are forwarded unchanged. Each registration gets its own invocation `State`; set rollback state
before changing temporary data. Cleanup runs in reverse order, even if preparation
throws or the registration is disabled during the call. Callback exceptions are
isolated and diagnosed once per registration. The original receives unchanged
parameters exactly once; its exception is not swallowed and cleanup still runs.
Recursive render calls get distinct state. Concurrent calls require consumer-owned
synchronization for any shared mutable state. Unsupported images or occupied entry
contracts reject registration without taking ownership of another hook.

### ESC menu rows and additional actions

`IngameMenuActions` is the single owner of ESC menu positions. Register and query
on the initialized Unity thread, using your mod GUID and a stable owner-local ID.
Providers and commands execute on Unity; consumers retain gameplay/session/MP
permission checks. Registrations and hooks last until process exit. Return null
or an invisible `IngameMenuActionState` to hide an action and release its position.
A visible disabled action still occupies its position.

Register with explicit `IngameMenuActionOptions`; the output handle invalidates the action.

**Breaking change in 0.21.0:** the former options-less overload
`TryRegister(ownerGuid, id, state, execute, out reason, order)` and the empty XAML resource
key `APISharedMenuActionButtonStyle` were removed. Binaries compiled against them fail with
`MissingMethodException`/an unresolved resource. Migrate to the overload below; for the
former automatic QuitMission/Left placement pass
`new IngameMenuActionOptions(IngameMenuRow.QuitMission, IngameMenuSlot.Left)`, or use the
additional page only. Placement conflicts are not resolved implicitly.


```csharp
IngameMenuActionRegistration menuAction;
var slot = IngameMenuActions.GetRowState(IngameMenuRow.QuitMission).Left;
// Claims includes hidden registrations; Current is the last-observed visible winner.
// This query neither invokes providers nor reserves the position.
if (!IngameMenuActions.TryRegister(MyGuid, "inspect", GetMenuState, OpenInspector,
    new IngameMenuActionOptions(IngameMenuRow.QuitMission, IngameMenuSlot.Left),
    out menuAction, out string reason))
    Log(reason);

// Call from an actual settings/session/state-change event, never a timer or frame.
menuAction?.Invalidate();
```

`IngameMenuActions.TryRegisterContent(ownerGuid, id, state, createContent, options,
out registration, out reason, order)` uses the same permanent registration,
placement/conflict and invalidation contracts for an inline `Noesis.Control` instead
of a generated button. Register on Unity. The factory receives an
`IngameMenuContentContext`: its `Menu` resolves resources for that view, and
`TryExecute(Action)` synchronously revalidates the current menu, visible/enabled
state and effective main/additional-page placement before executing a control action.
Use it for every committed edit; retain your own mission/authority checks. It does
not dispatch or replay work. A stale view or failed callback returns false.

Return a fresh unattached control for each menu view. The factory runs once when
first visible in that view; a factory failure hides only that registration until a
new view is created, revealing preceding slot claims. The broker preserves both
the control and its attachment on ordinary invalidations when placement is unchanged,
so text drafts and keyboard focus survive. Actual layout/page moves can change
focus; the same control moves to the additional page rather than being duplicated.
A replacement menu receives a new control and invalidates old execution contexts.
The consumer owns children, binding and keyboard behavior. The broker owns root
width, margin, enabled state and the optional `state.Tooltip`, scaled from the root
control's `FontSize`. `state.Text` labels diagnostics/occupancy rather than replacing
content. Existing button APIs, Vanilla objects and commands are unchanged.
See `RegisterInlineEditor` in the [menu example](../examples/ThirdPartyMod/IngameMenuExample.cs).

To reuse an original game button instead of adding or displacing an action, call
`IngameMenuActions.TryOverrideVanillaAction(ownerGuid, id, row, enabled, execute,
out registration, out reason)`. This applies to any `IngameMenuRow`. It creates no
placement claim or extra-page entry and retains the existing button's label,
visibility, style, command binding and identity. The `Func<bool?>` provider returns
null to keep Vanilla behavior, false to disable and consume the command, or true
to enable the button and invoke your action instead of Vanilla. It is evaluated
freshly at the click, including when the visible enabled state has become stale.
The consumer supplies its own authority/session checks and confirmation/pause flow.
If APIShared cannot take over a menu's layout (for example after a game update; the
error is logged), that menu stays Vanilla: the override neither changes the button
nor intercepts its command, and the provider is not called.

Only one permanent override may own a row. Conflicts and duplicate owner-local IDs
are rejected without replacing the earlier registration. Providers, commands and
registration run on initialized Unity. The mission-lifecycle capability must be
available because its existing menu-command dispatcher owns the interception;
registration rejects without changing the menu if that prerequisite is unavailable.
Use the returned handle or owner-wide
`Invalidate` after relevant changes. Closed-menu and recursive invalidation rules
are the same as ordinary actions. Provider exceptions disable and consume the
command; command exceptions are isolated without falling through to Vanilla.
Failures are logged once per registration, and later events may retry the provider.
Restoring null removes only the override's own enabled value: later foreign writes
are preserved. Before each Vanilla `Init`, APIShared removes only its own enabled
values; Vanilla's subsequent mode-specific writes take precedence, while buttons
that Vanilla leaves unchanged retain their original baseline. Existing
placement claims remain independent; if another mod displaces the original button,
the override still belongs to that original button rather than its replacement.

With APIShared 0.66.0 or later, hide an original button on both pages by calling
`IngameMenuActions.TryRegisterVanillaSuppression(ownerGuid, id, row, shouldSuppress, out reason)`
on initialized Unity outside menu callbacks. Identify the button with `IngameMenuRow`
and use an ID unique across your menu registrations. Each registration lasts until
process exit. Any provider returning true hides the original. When all providers
return false, its current game-mode visibility and ordinary placement apply.
Suppression affects local presentation. Mod controls can still occupy the row,
and the original retains its bindings, command and any registered override.

Providers run at menu opening, on return from a dialog, during menu action
revalidation and on owner invalidation while open. Call `IngameMenuActions.Invalidate(ownerGuid)`
after relevant changes. Provider exceptions count as false for that evaluation
and are logged once per registration. Cached occupancy shows the original claim's
last observed `State` and reports suppression separately via `IsSuppressed`.
See `RegisterHelpSuppression` in the [menu example](../examples/ThirdPartyMod/IngameMenuExample.cs).

Rows have stable `IngameMenuRow` names independent of mode-specific visibility.
Each has Left and Right; Vanilla is the Right fallback. A single visible button
uses the normal full width; two share a row. A mod can activate a position even
when its Vanilla row is hidden in the current mode. Right requires explicit
`replaceVanilla: true`. Competing registered mod claims, including hidden claims,
reject registration unless `replaceExisting: true` is specified. Registration
checks and accepts the claim together; a preceding occupancy query is advisory.

Buttons use Vanilla's unchanged `BTN_SH_GlowSDisable` style: a centered single
button is 300 layout units wide; a pair uses 181.25 each with a gap of 5 in a
367.5-wide row. Fonts, texture heights and state effects retain Vanilla geometry.
Long labels use an ellipsis without wrapping or reducing the font; truncation
does not automatically create a tooltip. The main menu keeps Vanilla's initialized height
unless an additional visible row needs space; scrolling is bounded in local UI units.
ESC tooltip text matches the button's rendered font size even when Noesis renders
the popup in a separately scaled view. Width, padding and borders follow the same
pixel ratio, with at most 420 menu units of width and a viewport bound. Only ESC
popups use this view-owned sizing; other tooltip resolution presets are unchanged.
Sizing runs on opening and layout events, without evaluating action providers.

Tooltips are opt-in through `new IngameMenuActionState(text, visible, enabled, tooltip)`.
The original three-argument constructor remains binary/source compatible and supplies
no tooltip. Null, empty or whitespace-only tooltip text means no popup; nonempty text
is shown exactly as supplied, without appending the button label or mod GUID. Supply
localized text and notify ordinary `Invalidate()` when it changes. Removing a tooltip
closes and detaches the owned popup. APIShared generates no label/owner tooltips. Vanilla tooltip objects, bindings and settings are
untouched, including on the extra page; APIShared navigation buttons have no tooltip.

The latest accepted explicit takeover wins among visible claims. Refreshing an
older claim does not raise its priority. Hiding the winner reveals the preceding
visible claim, ultimately Vanilla on Right. Takeover does not delete registrations.
`GetRowState(row)` returns immutable Left/Right snapshots, their Current occupant
and Claims in precedence order, including owner GUID/ID, Vanilla identity, cached
state and effective ownership. Before first evaluation HasState can be false;
closed-menu snapshots can be stale. Queries do not read native state or call mods.

`new IngameMenuActionOptions()` registers exclusively for the additional-actions
page. Visible displaced mod actions and visible, unsuppressed displaced Vanilla
actions also appear there once.
Entries sort by order, ordinal owner GUID, then action ID. Invisible actions take
no space; disabled actions remain listed. The extra-page button appears before
Resume only while the page has entries. Both pages support bounded scrolling and
two buttons per row, with a full-width final single button. Back returns to the
main ESC page. Escape closes the entire menu using Vanilla's existing close/pause
path; reopening starts on the main page. Vanilla buttons retain their actual
objects, bindings, commands and confirmation dialogs when moved to the extra page.

Providers are reevaluated on menu opening (including return from a confirmation),
explicit invalidation while open, and command validation. A handle invalidates its
action; `IngameMenuActions.Invalidate(ownerGuid)` invalidates all that owner's
registrations. Requests from other threads are posted and
coalesced on the validated Unity dispatcher. Closed-menu invalidations defer
provider work until opening. Do not issue invalidations on recurring ticks/frames.
Invalidating from inside a provider defers that demand until the next external
event, avoiding self-recursive refresh. Providers should be side-effect free.
A provider exception hides only that action and is reported once; subsequent
invalidation can retry it. Commands recheck visibility, enabled state, view identity
and effective placement; exceptions are logged once and commands are not retried.
A command opening another view owns whether to keep the pause menu, hide it for
a confirmation, or call `HUDIngameMenu.Close()` to restore the previous pause state.

`apiui:SharedToolTipSizing.Enabled="True"` (namespace `APIShared.ModSettings`)
opts an owned `ToolTip` into the common resolution presets: font sizes 23/30/45,
width, padding and border thickness. Values are applied on the Unity thread at
attachment and each opening. Its template must bind those properties. Use this
scaler alone in the tooltip style, without a competing SE scaler setter. The
behavior temporarily disables SE scaling for that tooltip and restores its prior
opt-in when detached. It does not choose a template, colors or duration; consumers
retain those. Unopted tooltips and Vanilla rollover text are unchanged.

## Lord statistic columns

Requires APIShared 0.19.0 or later. Register through `APIShared.Statistics.LordStatistics.TryRegister` on
Unity's main thread after APIShared initialization. Use your own mod GUID and a stable owner-local ID.
Duplicate identities are rejected with a reason. The persisted key is escaped GUID + `/` + escaped ID;
never persist catalog positions or translated labels. The
[example](../examples/ThirdPartyMod/StatisticsExample.cs) compiles against the public DLL only.

A definition supplies localized name, tooltip, a shareable `Noesis.ImageSource` provider and a batch
values provider. Optional themes are Economy, Military and PopulationMood; the default OtherMods
appears under “Other mods”. Use `decimal?` for numeric values; null/missing means unknown.
Optional formatting can add signs, precision or units; renderers sort the underlying decimal,
not the formatted text. Provider exceptions are isolated to the column, with bounded diagnostics
and a fallback for metadata/formatting. Later requests can recover. Results are copied and filtered.

The registry owns no table or data source. A separate renderer (initially LordOverviewTest) owns
sampling cadence, selected columns, UI and information rights. Without a renderer registrations
remain idle. A renderer subscribes `CatalogChanged`, then reads `GetCatalog` on the same Unity
thread. Catalog operations never call value providers. Catalog callbacks are synchronous, ordered
by revision, isolated and outside registry locks; reentrant changes queue later revisions. There is
no implicit replay. Callbacks and registration handles remain process-lived; deactivate through
`SetActive`, and use `RefreshMetadata` for changed localized metadata. Do not remove persistent
registrations during SHCDE's early plugin destruction.

Only visible, selected columns should be read in the current positive APIShared mission session.
With APIShared 0.79.3 or later, renderers can use `ReadForView` to evaluate each column's rule
against the local viewer and candidate lords. The standard rule covers the viewer's own lord,
allies, spectators, eliminated participants, the editor and confirmed host permission.
A column can supply a custom predicate such as `view => view.IsOwn`. A column can also opt in
to sorting hidden values using `sortHiddenValues`. That option discloses relative rank.
Only use `DisplayValue` for cells, formatting, icons and tooltips. Use `SortValue` for ordering.
The legacy `Read` method still uses the subset explicitly authorized by its caller for columns
using the standard rule. A column with a custom predicate provides its values through
`ReadForView` only, because applying that predicate requires viewer context.

The value provider gets one batch containing the IDs permitted for display or sorting.
A failed visibility predicate excludes the affected lord. An empty authorized roster, inactive
provider, invalid session or recursive read skips the provider. Callbacks execute on Unity's
main thread outside registry locks and the renderer's engine lock. Visibility predicates
must be read-only and non-blocking. Value providers acquire their appropriate native read lock
and return a fresh snapshot without mutating the game or HUD.
Renderers revalidate the session, viewer rights and each sampled column's `Revision` before publishing.
Use `RefreshMetadata` to notify the renderer when a column's visibility rule changes outside
the regular sampling cycle. Missing selections remain removable and reconnect by stable key.

### Source-relative popup sizing

For an owned custom popup with a template that binds FontSize, MaxWidth, Padding and BorderThickness:

```csharp
SharedToolTipSizing.SetReferenceElement(tip, sourceHudElement);
SharedToolTipSizing.SetReferenceFontSize(tip, 16f); // source HUD logical font size
SharedToolTipSizing.SetEnabled(tip, true);
ToolTipService.SetShowDuration(ownerElement, 60000);
```

The source-reference mode uses measured source/popup screen transforms, including separate Noesis
views. Sizes are absolute, updated on opening/loading and relevant size events, without frame polling.
A popup that is not attached waits for its view. Closed popups release source/viewport listeners.
Enabling takes exclusive sizing ownership from the Extender scaler; disabling restores its prior
setting. A null reference retains the existing 23/30/45 resolution presets for existing consumers.
The caller owns the dark/gold, white wrapped-text template and closes its popups when its HUD ends.

## Lord message replacement

Requires APIShared 0.47.0 or later. Register `LordMessageEvents` on Unity after
readiness, retain the registration and use `SetEnabled` for activation. Each of
audio, video and text can remain unchanged or select its own typed replacement.
Use `VanillaLordMessages.TryGet` for an existing Lord/category reference; private
mod resources and already-localized text do not require a global asset override.
The service changes actual presentation after native queueing and retains the
existing `PackagedLordPresentation` contract. See [Lord message replacement](LORD_MESSAGES.md)
for identity, ordering, callback rollback, resource preparation, coverage and
submission limits, and the [consumer example](../examples/ThirdPartyMod/LordMessageExample.cs).

## Packaged Lord presentation

Requires APIShared 0.20.0 or later.

Register with `PackagedLordPresentation.TryRegister(ownerGuid, registrationId, out registration, out reason)` on Unity after managed initialization. Publish immutable PackagedLordPresentationEntry values with registration.SetEntries. Entries bind one-based player IDs, current internal Lord identities, authored fallback names, complete lordmeta.json and an optional private asset-provider GUID. Clear with SetEntries(null) at session end, on abandonment and before replacing an unrelated selection. Hooks and registrations remain installed until process exit.

The consumer authenticates the selected package and all media paths before publication. Text/message lookups perform no filesystem access or callbacks; portraits use the Unity asset resolver and are cached on demand. Different claims never select an arbitrary owner. Localized fields fall back independently to English; missing titles in an explicit metadata document are empty. Complete original JSON remains available, including fields unknown to this API. Script Extender's global Lord catalog and Lua availability are unchanged. The adapter also fills Coop multiplayer restart names before encoding the same object that later supplies the HUD and save data; ordinary multiplayer keeps its original path.

Passing null metadata preserves the authored name while runtime full-name lookups obtain the nickname suffix from Vanilla's existing `text.txt` / localized generic-title fallback. The current internal name can identify a peer-local media donor and never replaces the authored name. Invalid nickname subtypes retain the authored name without a suffix. Direct SE metadata-title queries report no title for these entries; the original custom-text path remains available. Null and an explicit `{}` are different claims for full-name and title resolution. Non-title lookups retain their previous equivalence: otherwise identical entries with null and `{}` metadata still share their empty media claim, regardless of slot, owner or publication order. Such a title-policy conflict reports no unambiguous metadata title and retains the original custom-text fallback; it must not consult peer-local SE titles or emit registration-miss errors. The public `MetadataJson` property still returns `{}` for null input, and the pure `ResolveName` / `ResolveTitle` methods keep their metadata-only behavior; persist the original nullable metadata separately when that distinction must survive a roundtrip. This title fallback does not opt into local speech metadata, alter media claims or consume synchronized random numbers.

Omitting the provider GUID means metadata-only presentation. Set `allowGlobalMedia: true` only for an authenticated installed source using the Extender's legacy global asset mode; null alone must never opt into global file lookup. Missing optional media does not change synchronized message-clip selection. Asset providers must contain only verified presentation files and must not impersonate the source mod or register its scripts.

The consumer must revalidate the player slot against the current selection before starting. Coop restart names use the claimed entry's current internal identity, which may be a verified peer-local alias of the host's selected package. This does not authorize a different gameplay selection or configuration.

```csharp
if (PackagedLordPresentation.TryRegister(pluginGuid, "mission-lords", out var presentation, out var reason))
    presentation.SetEntries(new[] {
        new PackagedLordPresentationEntry(3, selectedInternalName, authoredFallbackName, completeLordmetaJson)
    });
// Retain the registration and call presentation.SetEntries(null) when leaving this selection.
```

## Mapper selection camera

`APIShared.Presentation.MapperSelectionCameraEvents` owns the managed
`EngineInterface.StartMapperItem(int)` boundary and the narrowly filtered native
family-building camera call. Register from Unity after native initialization, for
example in `ApiShared.WhenReady` on its startup callback. A late worker-thread
readiness callback is not a Unity dispatcher. `TryRegister(ownerGuid, id, pre,
post, out reason, order)` returns false when the audited native contract,
initialization or unique registration identity is unavailable.

Pre receives immutable `Mapper` and `SessionId`. Its only camera decision is
`SuppressCamera`; it cannot cancel selection, rewrite the mapper/player, or change
the result. Successful requests combine with OR. Pre also has registration-private
`State`. A throwing Pre loses its suppression request, while preserving its State
for its matching cleanup Post. Pre arguments freeze when that callback ends.

Callbacks run synchronously on Unity under the existing engine monitor, outside
registration locks. Pre order is ascending order/owner/ID; Post order is reversed.
An immutable registration snapshot serves the whole invocation; registrations made
inside a callback join the next invocation. No replay or deregistration is supplied.
Each registration's errors are isolated and logged once. Callbacks must not wait
for another thread that needs the engine monitor.

The original managed selection runs exactly once. Post always follows entered Pre
callbacks, including original exceptions, after this invocation's native demand
has been restored. Post supplies `Mapper`, `SessionId`, private `State`, original
`Result`, original `Exception`, and `SuppressionActive`. Result is -1 on an original
exception, which is rethrown unchanged after Post. `SuppressionActive` means the
scope was armed, not that a native camera request occurred or selection succeeded.
Nested originals have independent scopes. Commands issued from notification
callbacks bypass notification and suppression, then restore any enclosing demand.
Session/world invalidation prevents arming or restoring stale demand.

The native bridge omits only mapper selection's automatic centering. All other
camera callers retain the complete original path. Native view, control identity,
resource/footprint checks and placement ownership are unchanged. Consumers retain
their gameplay-mode and permission policy. For an optional replacement jump, keep
the selected owner/building identity in State, then revalidate scene, session,
world, owner, alive/type/global ID and tile in a successful Post before making an
immediate Unity camera change. Missing or stale targets should keep the camera
stationary; do not clear unrelated camera reports or enqueue stale cross-mission
camera work. This broker does not select a building or move the camera itself.

### Mapper start lifecycle

`APIShared.Presentation.MapperStartEvents` shares the same managed
`StartMapperItem(int)` hook with lifecycle observers that are not camera policies,
for example a mod that arms its own placement state when the player picks a mapper
item. It also covers editor and missionless starts. `TryRegister(ownerGuid, id,
starting, completed, initiallyEnabled, out registration, out reason, order)`
registers on the initialized Unity thread; the handle switches activation.

Per invocation the order is: `starting` observers (ascending order, owner, ID),
then camera Pre, the original selection once, camera Post, then `completed`
observers with the original result. `completed` is skipped when the original
throws, and the exception reaches the caller unchanged. Observers cannot cancel
the selection or change its result. A start issued from a lifecycle callback runs
the original and the normal camera path without notifying lifecycle observers
again. Callback failures are isolated from the original and from other observers.


## Building panel controls and per-building choices

Use [BuildingPanelSections](BUILDING_PANELS.md) to add a control to Vanilla's building panels
instead of patching `HUD_Buildings.xaml` and polling the open building: APIShared owns the host
and the detection and calls Opened, Updated and Closed on Unity. Use
[BuildingStates](BUILDING_STATE.md) for the player's per-building choice behind such a control:
owner requests are validated and applied on every peer in the same tick, saved with the game and
readable from managed and native simulation code. A table can opt in to applying one owner value
to all of the sender's living buildings of the selected type. Register a control's owner commands
as [building actions](BUILDING_PANELS.md#presenters-and-building-actions) so that spectator and
foreign-control mods that present another player's panel can use it without reflection.
For a custom building variant on a native type, such as a garrison on the stone barracks, register it
in the shared [building variant registry](BUILDING_VARIANTS.md), which marks and saves the buildings of
players and AI castles, and select it in panels with `BuildingVariants.IsMarked`. Register a
[recruitment-area replacement](BUILDING_PANELS.md#recruitment-area-replacements) instead of hiding
Vanilla's recruitment panels yourself, and explain its effective owner in your settings from its status.

## Local input and mod keybinds

Use `InputState.PhysicalModifiers` for physical modifier keys, `ReadModifiers` for
Noesis input events, and `ReadGestureModifiers` for UI gestures that still accept the
mouse when the keyboard is routed to the game. Use the game-action methods for Vanilla
actions that players can rebind. Use Script Extender press and release events for
edge-triggered behavior and query held state inside the relevant gesture callback.

After managed initialization on Unity, register one `ModKeybindRegistration` per action.
The owner and action IDs are stable. The registration's name and binding readers are called
on Unity. The edit predicate and normal settings setter control changes, the execution
predicate controls in-game activation, and the action only requests the existing command.
The game settings page lists registrations by mod. A mod can also call `BeginCapture` from
its own editor, pass its visibility predicate, and route active Noesis preview input through
`TryCapture`. Assignment ends on Escape, lost focus or a closed surface. Call
`NotifyBindingChanged` for settings changes made outside the shared editor.

For example, a preview overlay with an existing local binding can register:

```csharp
var shortcut = new ModKeybindRegistration(MyPluginGuid, "toggle-preview", "My Mod",
    () => Localize("TogglePreview"), new KeybindChord(KeyCode.B),
    () => settings.PreviewShortcut, chord => settings.PreviewShortcut = chord,
    chord => chord.Key != KeyCode.Escape, () => settings.CanEditPreviewShortcut,
    () => preview.CanToggle, preview.Toggle);
if (!ModKeybinds.TryRegister(shortcut, out string reason)) Log(reason);
```

The broker reuses the Script Extender input stream. Trigger matches use the exact modifier
combination and leave Vanilla input available. The editor warns about duplicate chords
without rewriting either binding. Keep local shortcut settings local and use the mod's
existing authenticated command path for effects shared in multiplayer.

## Ally gifts and send-dialog extensions

Use [AllyGoodsPanelExtensions](ALLY_GOODS_PANEL.md) to extend the send dialog without replacing existing controls or owning another mod's layout. New sections can select `AllyGoodsSectionPlacement.GoodsDialogBottom` to follow the marked visible goods frame, even if another mod enlarges the surrounding menu root. The original overload retains `PanelRootBottom`. Query `TryGetLayoutAvailability` after subscribing to `LayoutAvailabilityChanged`; this reports presentation availability, not gameplay permission.

`TryRegisterFooterControl` adds a compact launcher independently of section visibility. Multiple owners share one centered row and a bounded **More...** popup when necessary. Controls remain cached across selection and visibility changes; explicit content refresh or host replacement recreates them. Replacement layouts can declare the `GoodsFrame`, `Footer` and optional direct-child `FooterBackground` roles. Unmarked foreign footer content is never assumed to be decoration. See the dialog contract for geometry and failure behavior.

For an optional shared background, use `TryRegisterFramePresentation` with a fresh noninteractive decoration and immutable `AllyGoodsFrameOptions`: specify content padding, visual overflow, maximum extension height, viewport margin and section spacing. The first enabled profile in order/GUID/ID order wins; registrations start disabled and factory failures retain the standard presentation without trying a lower-priority profile. Consumers own all styles and metric values. APIShared assigns bounds and temporarily owns only the original frame's opacity when safe; foreign opacity bindings prevent joining. Legacy sections, footer controls and gameplay remain independent. See the dialog contract for caching and failure behavior.

Marker factories create durable controls per ware and host; update their Visibility on Unity and request rearrangement through the registration. Read the current selection again when executing a UI command. The compiled `AllyGoodsExample` demonstrates anchored sections, an explicitly configured frame presentation, a footer launcher and layout availability, and retains a separate legacy-overload example.

Use [AllyTransfers](ALLY_TRANSFERS.md) for immediate gifts only within the shared synchronous simulation context. Authenticate rule edits through the existing Chore channel and schedule matching deterministic decisions with native simulation ticks. Net transfer observations, source bounds and capacity are separate from UI command completion. Optional silent gifts use the explicit request overload and `CanSuppressVanillaChatMessages`; existing constructor calls retain Vanilla messages. Synchronize this option with the transfer decision; see the transfer contract for observer/nesting and unchanged sound/reaction behavior.

<a id="fixed-worker-production-bonus"></a>

## Worker production modifiers

For actual-output base quantities, fixed percentages and [per-level fear contributions](WORKER_PRODUCTION_BONUS.md#fear-levels), use the [worker production service](WORKER_PRODUCTION_BONUS.md). Register a process-held desired profile, inspect and present its typed status, and let shared mission admission activate the resolved rules. The channels use staged factors or fixed values. The legacy absolute-percentage facade remains supported. Consumer mods own settings and localization. APIShared owns mode-profile evaluation, exact saved credits, zero-output completion, transport and rendering.

For bonuses based on goods actually delivered, register a process-held observer with
`ProductionGoodsReceived.TryRegister`, then logically enable its handle only at
your synchronized mission boundaries. Check `IsAvailable` and surface its
`Diagnostic` when the configured feature requires it. See the [receipt contract](WORKER_PRODUCTION_BONUS.md#received-production-goods).

## Weapon workshop options

Register additional recipes with `WeaponProduction.TryRegister` during Unity
startup. Use `WithIngredientAmount` to set the cost per charge in the workshop's
native ingredient. The [weapon workshop guide](WEAPON_PRODUCTION.md) covers the
registration example, ingredient limits, Shift selection, AI, and requirements
for multiplayer and saved games.

### Workshop output in shared custom storage

Bind a registered `NativeStoredGood` using `WeaponProductionOptionDefinition.WithStoredOutput`
to reuse the existing native workshop/template pipeline. The shared producer owner
coordinates physical custom credit, native cargo debit and the critical save pair.
Registration ownership, Armory-only routing, current offline/editor admission and
native accounting limits are in the [workshop guide](WEAPON_PRODUCTION.md#produce-a-registered-custom-good).

For carry art or diagnostics, use `TryGetWorkerBatch` from an existing held-engine
boundary to read the tracked worker's latched option and phase. It supplies no
quantity or native-only inference. Follow the [identity, home and world lifetime
limits](WEAPON_PRODUCTION.md#observe-a-workers-latched-batch) and the opt-in
[compiled helper](../examples/ThirdPartyMod/CustomWorkshopExample.cs).

An existing external Armourer owner can qualify its carrier against the frozen
framework catalogue and worker state using [external custody verification](WEAPON_PRODUCTION.md#verify-external-armourer-custody).

## Huntable prey

Register further unit types for Vanilla Hunters with `HuntablePrey.TryRegister`
during Unity startup on every peer, and withdraw or restore them logically with
`TrySetEnabled` before or after a mission, driven by synchronized settings.
`HuntablePrey.Current` lists the types Hunters may hunt. The
[huntable-prey guide](HUNTING.md) covers priorities, unsupported types, mission
freezing, multiplayer agreement and what stays Vanilla behavior.

## Herds

Read and spawn Vanilla's animal herds with `Herds`, and register `HerdRouteEvents` handlers or
`HerdFlightRules` during Unity startup on every peer to keep herds in an area or calm. Decide
from simulation data and synchronized settings only; set calm marks and spawn herds inside a
`SimulationTickEvents` callback. The [herd guide](HERDS.md) covers threads, the editor and the
limits.

## Gatehouse geometry and closing range

`APIShared.Buildings.BuildingGeometry.TryGetSquareFootprintCenter` accepts the
minimum tile coordinates and side length of a square footprint. It returns the
center in native world coordinates, with eight units per tile. Tile boundaries
lie at multiples of eight and tile centers are four units farther along each
axis. An odd side length puts the result at the center of the middle tile. An
even side length puts it on the boundary between the middle tiles. This
calculation does not require a live map.

Within a synchronous gatehouse query, use
`APIShared.Buildings.GatehouseClosingRules.IsDefinitelyOutsideRange` with the
live gate and unit records. The method uses the current native distance origin
and the larger of the human and AI thresholds. True allows a consumer to skip
additional checks. False requires the usual evaluation, including when the
native rule could not be validated. Keep the rule stable during the query and
use the timing and origin capabilities to make configuration changes outside it.

## Typed construction costs

Use `ConstructionCostTarget.FromStructure(eStructs)` for a structure or HUD identifier, or
`FromMapper(eMappers)` for a menu mapper. Never cast between those domains. Factory calls
access no game state; equality coalesces known aliases. `Key`/`TryParseKey` use canonical
symbolic identities rather than numeric indexes. Invalid enums produce invalid targets.

After native readiness, `ConstructionCosts.TryGetDefault` and `TryGetCurrent` return
immutable `ConstructionCostValues` snapshots. Defaults are the present default table
(including intentional prior mod changes); current values are live base costs. Neither
applies free-building exceptions. `TryGetDisplayCosts` instead follows Vanilla's current
free-building and editor rules on Unity's thread, with a current play state.

`TrySetCurrent(target, eGoods, nonnegativeAmount, out reason)` changes one of wood, stone,
iron, pitch or gold for all players. The caller owns synchronization, authorization and
restoration; writes have last-write semantics. Both actual native and visual destinations
are checked before mutation. Native dock row 109 is readable but not writable because
Vanilla has no corresponding visual row. -1 is a consumer setting sentinel, not a cost.

`SupportsVanillaCosts` identifies a native row; availability and writable visual bounds
remain operation-time checks. Braziers have only a human-extra-cost identity. Never fall
back to unchecked SE cost methods when the service rejects a target. Unknown native
hashes disable this service independently until its table/layout contract is re-audited.

### Registered construction base costs

Mods that maintain fixed construction costs register once with
`ConstructionCostModifiers.TryRegister(ownerGuid, registrationId, out handle, out reason)`.
Call on the Unity thread after native readiness. The process-lifetime handle starts
disabled. `TrySetCosts` copies and replaces the entire configuration, keyed by
`ConstructionCostTarget` and material. Omit an unchanged material. Zero is a valid
fixed cost. Enable with `TrySetEnabled(true)` after setting the desired costs.

For each material, the last matching registration wins in ascending order, ordinal
owner GUID and ordinal registration ID. When a contribution ends, the next active
contribution becomes effective. When the last contribution ends, APIShared restores
each native or visual entry only while it still contains the value APIShared wrote.
The service tracks the two entries independently. A distinguishable direct write
becomes the restore value for that entry if the service reconciles an active rule
over it. A direct writer can change either table between reconciliations.

Use the same configuration on every peer at synchronized settings or mission
boundaries. APIShared updates the current native and visual tables, reapplies active
rules after a completed mission start and releases its writes at mission end.
For settings that are scoped to one mission, clear the handle's configuration when
that mission ends. Existing save settings decide the policy after a load; the service
adds no save record. Use `HumanConstructionCosts` for separate human-only charges.

### Stable horse slots

Use [StableHorseAccess.Current](../src/Buildings/StableHorseAccess.cs) when your
mod needs a stable horse as part of a larger simulation operation. Use
`CountAvailable` for availability and `FindAvailable` for candidates ordered by
building ID and zero-based slot. A candidate carries the building's global ID
and owner. A successful `TryReserve` is the point at which the link exists.
Check the unit's owner and eligibility before calling it.

Run mutations in the caller's existing authorized, serialized simulation path.
In multiplayer, execute the same operation on each simulating peer. The API
does not send commands or decide when a mod feature is active. Discard candidate
and unit identities at mission end. Undo a successful reservation with
`TryRelease` and move a reservation with `TryTransfer`. Both preserve stock.
For consumption, `FindLink` can verify an owned stable through the unit's
backlink or search all live stables to distinguish an unlinked unit from an
inconsistent link. `TryConsume` can also validate all occupied slots against
their units. Pass the caller's stock-reduction decision explicitly.
Use its receipt only to undo the change before returning from the same
synchronous game operation.

The game still owns the used-horse recount and replenishment timer. Availability
uses the current total, used count and fully empty slot pairs. Reservations use
the game's existing saved fields. The receipt is transient. Loading a save in
the current format skips the legacy migration that rebuilds reservations from
knights. Verify save compatibility separately if your mod supports older formats.

### AI building access exemptions

Register once on the Unity thread using your mod GUID and a stable local ID:

```csharp
if (AiBuildingAccessExemptions.TryRegister(ownerGuid, "ai-stable-access", out var handle, out var reason))
    handle.TrySetTypes(new[] { eStructs.STRUCT_STABLES }, out reason);
```

Keep the handle for the life of your mod. Publish your synchronized selection before
world admission. `TrySetTypes` replaces your selection and an empty collection
withdraws it. Invalid selections leave the old contribution intact. The effective
selection is the union of all contributions for the admitted world. A change to a
contribution is considered for the next world. A direct multiplayer restart
reuses the selection that the peers agreed to for the source world.

Use the native structure enum, for example `STRUCT_STABLES`. Stables, wells,
inns and healers have audited single-record construction paths. Supported native
types already exempt in Vanilla, including hovels and trade posts, are no-ops.
Compound candidates and menu aliases are rejected. The exemption covers AI
construction access and inaccessible-building demolition. Worker movement and
other building rules still apply. In particular, allowing a building that needs
workers to be placed does not make it operational without those workers.

`IsAvailable` and `UnavailableReason` describe local native readiness independently
of successful registration. In multiplayer, configuration is validated with the
existing simulation agreement before AI castles are constructed. Supply the same
list on all peers, including during save admission. If peers report different
native readiness before confirming the same list, they agree on the Vanilla
policy for that world. If a peer can no longer apply the confirmed rules at
native admission, APIShared rejects the affected load and reports the failure
to the other peers in that preparation.

### Construction material stock and quarry piles

While holding the game engine monitor in an active world, use
`ConstructionCosts.TryGetPlayerMaterialStock(playerId, out stock, out reason)`
to read the actual builder's wood, stone, iron, pitch and gold. Compare that
snapshot with `TryGetCurrent` for base affordability. Mission-specific free builds,
reservations and additional costs are consumer decisions. The stock read works
on the simulation thread and has no local-viewpoint dependency.

`QuarryPilePlacement.TryFindInitialCandidate` takes the top-left quarry tile
and a synchronous predicate for eligible pile coordinates. The native search
applies its own placement and path-component rules in native order.
`TryGetRelocationCandidate` returns the indexed perimeter candidate for the requested
attempt. The consumer owns target validation and relocation policy.
`TryWithInitialCandidateFilter` scopes an allowed pile tile to one synchronous
construction callback. Check the resulting quarry and pile records after construction.
Use the same engine monitor for these operations. The callbacks must not yield
or start another quarry build.

### Transforming path-component results

Use [PclReachabilityBroker](PATHFINDING_RULES.md#transforming-the-native-path-component-result)
when a mod needs to participate in the result of an existing engine query.

### Observing tile refreshes

Use [TileRefreshBroker](PATHFINDING_RULES.md#observing-the-native-tile-refresh) when
your mod needs to invalidate its own cache after the engine's tile-refresh helper.

### Refreshing path components

`PathComponentRefresh.TryRefresh(force, out rebuilt, out reason)` requires the
game engine monitor in an active world. Set `force` only if a consumer has
changed topology and must publish a new generation even when the game has not
marked the grid dirty. Otherwise a clean grid returns success with `rebuilt`
false. After a failed rebuild, skip the dependent operation.

### Human-only construction extras and refunds

See [Human construction costs](HUMAN_CONSTRUCTION_COSTS.md) for owner registration, effective quotes, reservations, persisted receipts and refund policies. Consumers retain mode authorization. Existing SE Post events alone are not payment commits.

## Shared unit relocation

Use `APIShared.Units.UnitRelocationService` (0.79.0+) for the common native unit-relocation entry. Acquire it explicitly during LibraryLoaded; register read-only policies with a native type filter and explicit `SetEnabled` transitions, then issue exact-lifetime requests only in the existing admitted simulation-tick scope. Do not retain private scanners, hook owners or return-address assumptions. The service supplies no route/job continuation or network authorization. See [the complete contract](UNIT_RELOCATION.md).

## Integrating obstacle and rally-point mechanics

Register ladder, gate, drawbridge and rally placement consumers with APIShared
0.90.0 during native LibraryLoaded using a unique owner GUID and registration ID.
Gate and ladder handlers share the ordered synchronous continuation used by
player commands. Rally placement combines enabled requests from all owners.
See [mechanics and lifetime contracts](PATHFINDING_RULES.md#shared-obstacle-and-rally-point-mechanics).

## Group command scopes

For the native movement and waypoint entry points, see [Native commands and route output](PATHFINDING_RULES.md#native-commands-and-route-output).

Register an owner-local participant with `TribeCommandEvents.TryRegister` on
the Unity thread at plugin startup. See the [compiled example](../examples/ThirdPartyMod/TribeCommandExample.cs). Begin receives the original group ID and
command kind. Return private state from Begin and release it from End, including
after an exception or veto. `acceptedTarget` sees the effective mutable target
arguments after ordinary Script Extender Pre callbacks. It may still veto.
`returned` sees the publisher's final result, which may be a veto's result.
Use `TryGetNativeResult` in completion callbacks to check whether the existing
effective-order observer saw the native routine return. Leave ordinary Extender
subscribers in place for simpler observation that does not need these boundaries.

Participants are ordered by priority, owner GUID and registration ID. Completion
unwinds in reverse order. Callbacks run synchronously on the publisher thread.
Declare the APIShared dependency that supplies this API. A registration failure
reports unavailable support; features depending on the scope can stay dormant.
