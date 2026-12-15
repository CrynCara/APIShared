# Architecture

APIShared is one process-wide BepInEx service library. Assembly identity `APIShared`
and plugin GUID `APIShared_Serp` are stable. Its public entry point binds a caller's
GUID without installing hooks or reserving a capability.

## Purpose

APIShared is a shared foundation for independently developed mods. It gives mods
reusable access to the game and coordinates changes at places where several mods
may interact. It builds on the Script Extender's existing APIs and events.

- **General game APIs** expose typed facts and relationships, such as a
  building's type and owner or the object occupying a tile. A consumer that
  needs to identify hovels compares the returned building type with the
  corresponding enum value.
- **Shared helpers** combine queries or calculations when multiple mods would
  otherwise repeat substantial or error-prone logic. A helper could resolve a
  stockpile connection tile to its registered structure or find the distinct
  buildings within a distance of a tile. Each result can serve different features.
- **Shared hooks and coordination** give overlapping integrations one hook
  owner and documented rules for callback order, conflicting writes and failure
  handling. Shared registration, ownership and compatibility mechanisms help
  independently developed mods work together across game and dependency updates.

Consumers decide which objects qualify for their feature, when it is active and
what happens with the result. A helper that needs a policy can offer a documented
default for common cases and let the caller supply a different rule.

## Responsibilities

`Economy/Storage` owns registered virtual stock in exact native Armory/Granary
pools: its private Content ledger, physical allocations, shared capacity cohort
and matching archive pair share one lifetime. Bounded external cargo extends that
same world-owned state and checkpoint, with its own creation replay stream;
consumers retain production evidence, custody, hauling, visuals and authorization.
See [native storage and external cargo](docs/NATIVE_STORAGE.md).

`Economy/WeaponProduction` retains native recipe/batch/transport ownership and can
bind a registered custom Armory output. Its optional early delivery cohorts use a
trusted cargo/storage commit; the existing critical save writer freezes and verifies
that related state together. Consumer recipes and presentation stay outside these
mechanisms. Opted-in legacy storage imports can jointly publish already-paid native-timed
Armourer manufacturing into this same owner without a second ledger or actor write;
see [workshop output contracts](docs/WEAPON_PRODUCTION.md).

The Content assembly also owns the caller-instantiated virtual-goods ledger in
`APIShared.Goods`: bounded balances, atomic changes, replay receipts, reservations
and canonical snapshots. Consumers share one instance per authoritative mission
and retain native transactions, lifecycle, save registration and network policy.
It adds no runtime hook or global catalog; see [custom goods](docs/CUSTOM_GOODS.md).

`Content/APIShared.Content.csproj` targets .NET Standard 2.0 and has no game,
Extender, Unity or BepInEx dependencies. It owns the GUID-separated JSON namespace
reader in `APIShared.ModData` and schema-3 mission-settings documents/codecs in
`APIShared.ModSettings`, using the repository's internal JSON source by project-local
source link. ExtendedData.Core retains its original public model identities through
adapters; the schema algorithm is implemented once in Content. Runtime settings, network authority and file selection
remain outside it. The main package ships both assemblies; consumers reference
Content with `Private=false`. Its public surface has a separate compatibility baseline.
Existing types in APIShared.dll retain their assembly identity.
The Framework project builds Content through an incremental `dotnet build` target
and references its output. This keeps the existing Framework MSBuild usable even
when it cannot resolve the installed SDK's SDK-style projects itself.

Packages containing Content extend the bootstrap pair with `ContentSHA256`.
Offline ZIP/map validation and the bootstrap validate these bytes, including after
initial selection. Historical pairs without Content retain their original shape;
an unclaimed Content DLL is rejected. Upgrade the complete package together: old
bootstrap binaries cannot validate the extended pair. Build proofs also cover
Content sources, project configuration and output files.

Content also owns the byte-level `.trail` container reader (`APIShared.Maps`): restart
block and map extraction without parsing sections or decoding the restart payload.
Choosing files, packages and whether an extracted map is usable remains with consumers.

`Missions/CoopAiStartImportService` is the single owner of `AIVLoader.UploadDefaultAIV`.
The mission lifecycle notifies it inside the native multiplayer initialization of a
Coop start attempt, where it collects immutable plans from registered providers, and
again when the attempt finishes. Selection, transport and package authority stay with
the providers (BugfixesAndQoL's lobby synchronization, ExtendedData's packages).

Content also owns bounded mod-data document/namespace validation and caller-owned
stream decoding. Runtime `ModDataAccess` owns current-archive/local-file reads and
one optional confirmed selected-Lord callback. It caches no content. ExtendedData
retains Lord selection/transport authority and supplies the current verified source;
its legacy facade adapts results. See [mod data access](docs/MOD_DATA.md).

The separate `bootstrap` project implements the
[early plugin activation boundary](docs/DEPENDENCY_BOOTSTRAP.md) and runs the Workshop installation pass
([safe installation](docs/WORKSHOP.md)) before the chainloader. It does not reference
the main APIShared assembly; it binds the selected runtime by a validated package
pair and owns its hooks for process lifetime. It is outside the runtime source glob. Its `src/EarlyEntry` contains the minimal
listener entry, `src/DependencyCorrection/HookRuntime.cs` owns the BepInEx
observer, `src/Package` owns pair validation, and `src/Diagnostics` owns tracing.
`src/Workshop` runs the [Workshop installation pass](docs/WORKSHOP.md#installation-preloader-swap)
from Finish with the source-linked `src/Workshop/Install/WorkshopSafeInstall.cs`.
Package/build tools remain under `tools`; isolated tests live under
`tests/DependencyBootstrap.Tests`. This assembly boundary is required by its earlier
load phase; it is not a second public APIShared service runtime.

| Area | Purpose |
|---|---|
| Core | Initialization, capability diagnostics, ownership, native infrastructure and the public native-site registry |
| NativeKnowledge | Immutable field identities, independently qualified meanings and bounded raw reads from caller-owned views |
| Compatibility | Internal, binary-validated interoperability corrections for optional mods; no public capability |
| ScriptExtenderFixes | Binary-validated corrections for Script Extender and bundled dependencies |
| ScriptExtenderReplacements | Opt-in public alternatives to specific SE methods; no interception of existing callers |
| Missions, Lobby | Shared observations and immutable state notifications |
| Players | Player defeat state, player colours, player views and spectator input control |
| GameModes | Context capture, registered launch evidence and optional caller-defined permission profiles |
| ModSettings, Savegames | Settings UI integration, presets, convergence and persistence |
| Networking | Owner-bound Chore channels, control-plane messages and presentation dispatch |
| Units, Pathfinding, Diagnostics | Command interception, recruitment policies, unit settlement, queries and advanced integrations |
| Audio | SFX and unit-voice presentation, audited source contexts, prepared voice resources and shared rule events |
| Presentation | Shared UI presentation and grouped Lord-message audio, video and text replacement |
| Economy | Shared market/production rules, exact output compilation, admission and validated native ownership |
| Workshop | Steam publishing, receipt-based plans, staging and the preloader installation swap at the next start |

Participant inspection uses the existing lobby registrations and
`ModSettingsApplication.Endpoints` snapshots. One discovery implementation supplies
automatic savegame selection and the public diagnostic catalog; consumer UIs reuse
its decisions. Purpose-specific checks preserve savegame-only exclusions and the
authoring current-value probes. Individual metadata/snapshot failures are isolated. This adds no
provider registry or network/application engine.

The runtime's `MissionModSettingsPreparation` owns host-value capture, override
conversion validation and detached defaults/player/fixed source materialization.
It shares existing property discovery and preset conversion, with the Content codec
as the mission wire contract. `MissionModSettingsSession` owns application, temporary
endpoint ownership and cleanup for mission-dependent Host values only. Personal
Player/Local and opt-in mission-independent Host values remain in the owned personal
store; their persistence and restart provenance are independent of mission restoration.
Author-rule capture/save materialization share one
implementation. ExtendedData retains content lifecycle decisions, source registration
and file ownership. Actual lifecycle adoption is explicit; no second registry is added.

Runtime Maps owns the shared multiplayer name/CRC lookup site; content providers retain
active-context selection and package integrity. Lobby system-message classification owns
the local Vanilla renderer site without sending packets or changing gameplay authority.
Both services use permanent owner-bound registrations and do not modify global catalogs.

Directories help navigation; public namespaces define the contracts. Capabilities
use `APIShared`; settings and general profiles use `APIShared.ModSettings` and
`APIShared.GameModes`. Caller-defined profiles never constrain an unrelated mod.
Static interception brokers use `APIShared.Commands`, `APIShared.Presentation`,
`APIShared.Recruitment`, `APIShared.Economy` and `APIShared.Buildings`; their shared Pre base contract uses
`APIShared.Events`. These brokers complement the capability entry points.
The unit-settled observation broker uses `APIShared.Units`; simulation ticks, the mission
clock and the Peace Time reader use `APIShared.Simulation`; Lord metadata in the Content
assembly uses `APIShared.Lords`.
The formations command engine, work-target policy and route core orchestration
belong to the Pathfinding mod. APIShared supplies the targeted public
route-search preference events used by that publisher and third-party observers.

## Finding and extending a feature

Start with the feature's subject, then its public contract. Keep implementation and
hooks beside that feature; a hook is an implementation mechanism, not a separate
product area. General native mechanisms live in `Core/Internal/Native`.

```text
src/
  Core/                         entry point, initialization, capability ownership
    Events/                     shared interception registry and managed hook infrastructure
    Internal/Logging/           shared log formatting, failure throttling and runtime health
    Internal/Native/            pattern resolution, memory, native reservations, inline-stub checks and installation
    NativeSites/                public native-site registry and APIShared's own site groups
  NativeKnowledge/              stable field catalog, evidence and hash-bound raw readers
  Compatibility/                binary-validated corrections for optional mods (Fixes wheat sale)
  ScriptExtenderFixes/           audited Extender/dependency corrections and permanent managed hooks
  ScriptExtenderReplacements/    explicit public replacements and their migration documentation
  Automation/                   opt-in in-process test automation
  Audio/                        shared playback events, context capture and binary contracts
  Economy/                      market, ally-transfer, popularity and worker-production native owners
    GoodsWallet/                direct native gold and callback-free prepared virtual-stock publication
    WeaponProduction/           weapon workshop recipes, selection, batches and HUD
  Wildlife/                     herd runtime and huntable-prey registrations
  Sight/                        Vanilla line-of-sight queries and sight-blocking building rules
  Missions/                     mission contracts, state and event relay
  Networking/                   owner-bound Chore, authenticated Chore and control-plane channels
  Simulation/                   native map ticks, mission clock and Peace Time reader
  Players/
    ViewIdentity/               shared player-view identity core, Save scope and runtime root
    Control/                    spectator input boundaries and the input-actor owner
  Workshop/                     package contracts, file policy, Steam callbacks and UI
    Install/                    installation core shared with the preloader (staging, swap, recovery)
  Buildings/
    Repair/                     repair contracts and service
    Gatehouse/                  timing, origin and drawbridge coordination
    EnemyProximity/             enemy-unit proximity policies, registry and read-only native query
    State/                      owner-bound per-building values, request Chore, save record and native layout
  Presentation/
    Events/                     named HUD Pre/Post publishers
    UiWork/                     owner-bound deferred Unity work and coalesced refreshes
    AllyGoods/                  ally goods-panel selection, extensions and adornments
    BuildingPanel/              shared building-panel host, open-building detection and sections
    IngameMenu/                 in-game menu rows, actions and tooltips
    MapperCamera/               mapper camera bridge and selection-camera events
    VisibleMap/                 visible map render bounds and events
    TroopActions/               troop-action HUD owner, buttons, layout and paging
    BuildingTooltip/            compatible building-text adapter and selection
    Tooltips/                   general tooltip contributions and shared rendering
    UnitHud/                    HUD contracts and implementation parts
    HudExtras/                  independent side-HUD buttons, layout and rendering
    BriefingGold/               briefing gold contracts and service
    Lords/                      packaged Lord presentation and Coop restart names
    Paint/                      shared managed draw sites: body sprites, tiles, chevrons, tile colour, map layers
  ModSettings/
    Presets/                    contracts, host adapter, controller, catalog and storage
    Lobby/                      per-player synchronization and convergence
    UI/                         search and tooltip presentation
    Internal/                   JSON parser and atomic file replacement
  Units/
    Identity/                   exact owner-local troop variants, immutable views and versioned identity persistence
    Selection/                  unit access, local and marked unit selection
    AiMilitary/                 AI military placement, orders, quota and engineering provenance
    Commands/                   managed GameAction Pre/Accepted/Post contracts
    Recruitment/                request arithmetic and shared material-display IL policy
    Settled/                    unit-settled contracts, settle tracker and SE subscription owner
  Pathfinding/
    Assassin/                   assassin route and attack integrations
    GateRoutes/                 shared gate/bridge policy bridges
    Moat/                       elevated moat AI state
    Routes/                     public Pre/Post route-search preference contracts
```

Other small subjects (`Lobby`, `GameModes`, `Savegames`,
`Diagnostics`) remain shallow. Add subdivisions when distinct
responsibilities actually exist, rather than creating empty template directories.
Folder paths do not change C# namespaces or public API identity.

`src/Workshop/Proton` owns internal Linux/Wine path and process helpers. The independent
`proton-fix` project source-links those helpers without an APIShared runtime dependency.
Its manual preloader owns the Extender installation correction. See
[ownership and lifetime](docs/WORKSHOP.md#independent-linux-first-install-patcher).

## Deciding what belongs here

APIShared coordinates services that multiple mods need to share in one process:
hook ownership, observations, registrations, presentation contributions and settings
protocols. A feature does not belong here merely because it needs a native hook.
Mod-specific activation rules, localized explanations and author preferences belong
to the consumer. Consumers configure shared services through explicit contracts;
general services should not infer these decisions from known plugin GUIDs.

Pathfinding's tile-refresh broker owns one opt-in native observation entry. Its
published hook has a native dormant path, and prepared consumers enable their
registrations after their own startup succeeds. Terrain selection, cache state
and redraw policy stay in the consumers. See [tile refresh](docs/PATHFINDING_RULES.md#observing-the-native-tile-refresh).
The reachability broker shares the same native startup ownership and active snapshot
machinery. It captures the direct native caller and leaves reachability policies to
consumers. See [path-component results](docs/PATHFINDING_RULES.md#transforming-the-native-path-component-result).

Native market query ownership belongs to Economy/MarketPriceEvents; consumer AI
settings and player classification remain in the consumer. The two native helpers
serve both AI trade and ally valuations. Their fixed-image ABI and backend contract
are validated before publication; their hooks remain installed for the process.

Economy/AiMarketSellPolicies separately owns final reserve and pre-booking quantity
spans. Ordered optional adjusters compose before OR-combined native safety. The
shared service has no default gameplay policy; consumers own synchronized settings.
See [AI market sell policies](docs/AI_MARKET_SELL.md).

`Multiplayer/MultiplayerResyncEvents` owns common native repair notifications.
`MultiplayerResyncData` adds bounded, versioned host records and the shared completion
barrier. Its static runtime owns registration, native/Steam adapters and process
lifetime; the internal `MultiplayerResyncDataSession` is the single production
state machine, also instantiated by deterministic multi-peer tests with injected
transport, clock and world facts. Consumer codecs, tile rules, purchase bookkeeping
and the choice to reset rather than transfer state remain in each mod. See the
[provider contract](docs/THIRD_PARTY_GUIDE.md#host-authoritative-mod-data-during-repair).

`Economy/WorkerProductionModifiers` prepares base amounts, fixed percentages and
per-level fear contributions together for mission admission. The native production
owner consumes the prepared rules, and the shared save and multiplayer owners
coordinate the state required by those rules.
See [worker production modifiers](docs/WORKER_PRODUCTION_BONUS.md).

`Economy/WeaponProduction` owns the mission recipe catalogue, workshop selection
and batch state. It uses shared worker-production admission and world restoration
to keep workshop choices consistent across peers and saves. Consumer mods own
recipe definitions, localized names and AI decisions. See
[weapon workshop recipes](docs/WEAPON_PRODUCTION.md).

Customized launch owners register typed snapshot providers in `CustomizedLaunchOrigins`.
The registry combines evidence without naming or reflecting over consumer assemblies.
Each consumer owns its launch state and save protocol; APIShared owns validation and
conflict handling when capturing the common mission context.

Consumers may retain a `GameplayModeGate` and feed it their lifecycle notifications.
The optional settings-mode presentation shares their profiles, uses stable local row
keys and adds a background without changing editing authority or persistence.
No author-specific mode tables or automatic lifecycle ordering are introduced.

Separate components by responsibility and state, not just file length. Partial
files can make one coherent hook owner easier to read, but do not create independent
components. Keep implementation tests with the implementation so a contributor can
change shared behavior without obtaining a separate consumer workspace. Consumer
tests should exercise how that mod uses the shared service.

For a new service:

1. Put caller-facing options, results and registration interfaces in a named
   `FeatureContracts.cs` beside that subject's service. Reuse existing services
   before introducing another public contract.
2. Keep ownership, registrations and availability in the service/capability.
   Separate substantial behavior into named implementation files. For example,
   the HUD service has `Registrations`, `Categories`, `Recruitment`,
   `DetailsAndArmy`, `Images` and `Hooks` parts.
3. Give a hook or closely coupled hook group a descriptive file. Keep independent
   interception and validation responsibilities visible in the feature directory.
   Put its native validation next to it or in a dedicated `NativeContracts` part.
   A shared interception point has one owner and dispatches to its features;
   features must not independently install competing hooks on that address.
4. Connect the service through `ApiSharedRuntime` and the public entry point only
   when it is generally useful. Document it in the API catalog, add an example
   where useful, and test observable behavior in the appropriate suite.

Partial classes here divide one existing service, not independent runtimes.
`UnitHudPresentationService` owns the shared state across its named parts. Initialization and published-hook lifetime stay centralized. Put a new
operation in its feature part; do not grow the state or initialization file with
unrelated algorithms. A small coherent feature can stay in one file.

Command dispatch, native selectors, formation planning and marker rendering belong
to their consumer mod. APIShared does not contain the engine or its handler contract.
Its shared pathfinding bridges and public route-search events coordinate only the
documented cross-mod integration points.

The AI construction diagnostic hooks, snapshots and disposable-save probes are owned
by their diagnostic mod. Observation points inside BugfixesAndQoL connect to that
mod through a small internal sink; they do not create a public APIShared service.
The generally useful AIV build-step observer remains here.

Unused services must exit before collecting observations or constructing event
payloads. AIV dispatch reads an immutable registration snapshot and calls Vanilla
directly when it is empty. Lobby capture starts with the first observer; defeat
observation starts with the first subscriber's simulation-tick baseline. Marked
selection tracking starts with an observer or a successful cache request.
Unit settlement subscribes to Script Extender events at its first registration.
Dormant internal HUD subscriptions do not create demand in shared event brokers.
Keep capturing lambdas in separate active-path methods: an early source-level
return alone does not prevent compiler-generated closure allocations.

Consumers own diagnostic analysis, histories and lookup-failure logging. UnitAccess
returns its failure reason without tracking call sites or logging automatically.
The compatible opt-in scroll diagnostic performs no formatting while disabled.
Readiness, validation and isolated callback error reporting remain service duties.

## Publication

### Managed native-run exclusion

The existing managed run hook in `MarkedUnitSelectionAPI` remains the sole owner.
`Economy/WorkerProductionRunGate` admits the complete cached Original before
Vanilla can borrow a buffer. Its internal `WorkerProductionRunPublication` helper
accounts only for earlier null-boundary fallbacks, then closes and drains that gap
when a trusted shared owner explicitly binds NativeRun suspension. Normal nonnull
calls continue directly through the published gate; there is no second hook or
all-run tracking service.

Binding is opt-in and process-lived. Independent holds change their own epoch and
count without restoring production generation, admission or faults. Initialization
retains a bound publication and rejects a changed engine monitor. With no binding,
the previous replacement and forwarding policy remains. The implementation is an
internal foundation; no public client or production suspension caller is attached.
See the [scope and lifetime contract](docs/WORKER_PRODUCTION_BONUS.md#internal-nativerun-exclusion).

Before managed publication, Awake attempts the optional
[Fixes wheat-sale correction](docs/FIXES_COMPATIBILITY.md) synchronously. This
one-time startup operation has no LibraryLoaded/tick retry or teardown path.

Additional weighted route calculations publish through `Pathfinding/Routes`.
`RouteSearchContracts` contains caller-facing arguments and results;
`RouteSearchEvents` owns process-lifetime registrations, stable ordering and callback
isolation. A publisher, such as the command planner, calls the public
`RouteSearchEvents.BeginSearch` before its existing calculation and completes the
returned operation after live-edge validation. Observers can change preference costs or skip the
additional search; they cannot broaden traversal permissions or replace native
publication. This shared extension stays separate from the mod's command algorithm.
Use Script Extender events for existing unit-order interception rather than
installing another hook. See the API catalog for skip, exception and thread rules.

`APISharedPlugin.Awake` publishes managed services. `CrusaderLibrary.LibraryLoaded`
initializes native services. `ApiSharedRuntime.ProcessInstance`, static registries
and persistent publishers retain services after startup cleanup. Global completion
and individual capability availability are separate; one native failure must not
disable independent managed services. Each `LibraryLoaded` step runs inside the error
boundary `ApiSharedRuntime.RunNativeInitialization`, so a throwing step cannot skip
later steps or leave the global state `Pending`.

Readiness callbacks run outside the initialization lock with exception isolation.
There is no implicit thread dispatch. Registration ownership, ordering, replay and
callback contracts are described in the [API catalog](docs/API_CATALOG.md).

## Settings and dependencies

Networking owns reusable packet submission and receive-context rules. Consumers
register through `ModApiClient.Network`; process-owned registrations retain channels
and Extender subscriptions. Chores execute synchronously in simulation context;
control-plane packets are copied before FIFO Unity dispatch. Packet schemas,
authority, session epochs, acknowledgements and gameplay handlers remain consumer
contracts. `ChoreTransport` adapts existing packet registrations without changing
wire IDs or registering an additional envelope type. It preflights the public
Extender send; its void return and internal Steam fallback are not upgraded into
an atomic delivery guarantee. No competing native transport hook is installed.

Stable channels share a single explicitly registered Extender carrier. Their
managed receiver selects the typed deserializer by the exact owner, route,
transport and protocol version. The existing native Chore dispatcher verifies
the complete carrier frame before senderless routes run. Lobby compatibility is
exchanged through Steam member data, independently of the packet allocator.

The authenticated Chore channel validates the native pending-slot issuer and the loaded
raw-submission adapter. A process-owned managed dispatcher scope binds the native blob
and packet ID before typed deserialization; unrelated packet IDs take the original path
without native reads. The raw submission serializes once, requires the original
participant's enqueue viewpoint and never selects Steam fallback. Transport identity does
not authorize foreign gameplay. Startup ordering lives in `Networking/NativeChoreRuntime`;
see [authenticated Chore channel](docs/THIRD_PARTY_GUIDE.md#authenticated-chore-channel).

The mission lifecycle keeps a private native-world identity: successful loads create it,
and load/unload invalidates it before observer delivery. Player views, view identity
protection and spectator input control use it to bind state to one world.

Player views and control: `PlayerViewIdentityRuntime` (`src/Players/ViewIdentity`) owns the
single process-wide view-identity core and its leases, shared by the common Save writer,
the raw Chore submission and the local-ID correction. `PlayerPerspectiveAPI` owns view and
input-actor ordering under the engine monitor; `LocalInputControl` is the only writer of the
spectator input actor. A world change resets the actor without a deselection command and
then clears the selected original-spectator view. See [player views and control](docs/PLAYER_CONTROL.md).

The preset view model owns UI bindings, commands and role/context presentation.
Its small `PresetHost` adapter implements the internal `ILobbyPresetHost` boundary:
live settings target, application backend, authority/context and completion callbacks.
`LobbyPresetController` owns the preset protocol independently of the ViewModel.
Its named parts handle the catalog, snapshots, transient missions and persistence;
they share one controller state and are not separate runtimes. Property setters still
belong to the participant, and the existing applying guard prevents reentrant partial saves.
`LobbyPresetStorage` owns binary file I/O, atomic replacement and corrupt-data
backups. `PresetAtomicFilePublisher` owns bounded publication retries and destination
replacement independently of lobby convergence; its tests run without the game.
`PersonalSettingsWriteQueue` bundles the file writes of single edits; the working state
changes at once. `PersonalSettingsWriteRuntime` flushes pending writes on the Unity thread
after a quiet period (shared UI frame work, demand only while a write is pending), at
mission lifecycle notifications and at `Application.quitting`; launch preparation, mission
entry and explicit preset saves flush their own controller.
The controller composes the existing envelope and determines which values
may be saved; storage receives the completed payload. Tests can exercise this protocol
through a plain settings host without constructing a Noesis page or subclassing the ViewModel.
Published preset contracts, JSON schema, file discovery and dialog row models live
in separate files. `ModSettingsWorkingSources` owns the optional source-provider
registry. Schema changes belong in `ModSettingsPresetJson`; provider discovery and
filesystem boundaries belong in `ModSettingsPresetCatalog`. Dialog models adapt
those contracts for XAML without owning file I/O or source selection.
Per-player state owns lobby convergence. Settings, presets and saved-game data keep
their existing formats. Internal JSON parsing and atomic publication are owned by
APIShared; no source links or automatic synchronization connect them to a mod workspace.

The compiled runtime uses the real installed game and Extender assemblies.
[Native compatibility](docs/NATIVE_COMPATIBILITY.md) describes native ownership and
update checks. Native catalogs and tests express supported contracts, not a universal
promise that an arbitrary game build is supported.
The managed public surface and the internals that InternalsVisibleTo consumers bind are
recorded in the [API compatibility baseline](docs/API_COMPATIBILITY.md).

## Development

Explicit public SE replacements live in `src/ScriptExtenderReplacements`, with
[contracts and migration guidance](src/ScriptExtenderReplacements/DOCUMENTATION.md).
Their pathfinding-table state is validated during native initialization and
published before readiness. They do not belong to the automatic hook-based fixes
below and do not change existing SE callers.

APIShared also supplies narrowly scoped bugfixes for Script Extender and its bundled
dependencies. Their implementation lives in `src/ScriptExtenderFixes`, separate from
public capabilities and gameplay services. Fixes must validate the affected binaries
and method contracts, preserve foreign-mod callbacks, and fail closed independently
of other APIShared services. No consumer registration or author-specific mod is required.

The popularity display correction uses the existing GuiChecks Post publisher and
mission lifecycle, with detached report calculations and reusable SE-value snapshots.
Consumer settings and override ownership remain outside APIShared.

The interpolate-event optimization validates actual receivers before delivering a pooled
argument. Unknown or retaining receivers receive a fresh object for the entire remaining
notification. The private copy of the audited R3 loop preserves its dispatch rules without
patching shared generic code or locking callbacks. Nested calls and other threads allocate;
finally-based cleanup needs no frame callback. See the
[Script Extender fixes](docs/SCRIPT_EXTENDER_FIXES.md).

The UU-ImGUI shutdown fix was audited against UU-ImGUI 1.6.7 bundled with
SHCDE-SE 2.14.1. It accepts other binaries only by the contracts it actually uses,
not by file hash; the configuration and compatibility limits are documented in the
[Script Extender fixes](docs/SCRIPT_EXTENDER_FIXES.md). Permanent
hooks and native resources survive until process exit. When upstream fixes a defect,
re-audit the installed code before retiring the fix; a version number or changelog
entry alone is not proof of equivalent behavior.

The [projectile-event correction](docs/SCRIPT_EXTENDER_FIXES.md#projectile-event-ids)
is linked into the early bootstrap from `src/ScriptExtenderFixes/ProjectileEvents`.
It limits the private registration edit to the audited Extender releases and
verifies their actual IL and native contracts before changing the callbacks.

Other SE compatibility paths use the declared minimum version and the actual required
managed contracts. The same
applies to other third-party mod and loader components: required features, a
minimum version or a runtime behavior probe, never their file hash. Workshop
staging and the development dependency bootstrap validate signatures, managed
bodies and IL transformations before publishing hooks. Native game contracts
remain independently hash-bound.

The solution contains the runtime, two local integration suites, a game-independent
core suite and public consumer examples. Test-only packages never become plugin
dependencies. The standalone build uses no neighboring repositories. Additional
mod integration tests belong in their consumer repositories.

## Feature-specific guides

Audio owns shared playback interception, source attribution, native source events
and clip lifetimes. Consumers own their sound policies; native-context availability
is independent of managed playback. See [Audio](docs/AUDIO.md) for contracts, implementation and measurements.

Workshop owns publishing, receipt-based plans and installation. Confirmed changes
are staged during the session; `src/Workshop/Install` is source-linked into the
dependency bootstrap, whose preloader swaps whole plugin folders at the next start
before BepInEx loads plugins. Its persistent staging integration cleans previous
APIShared releases; foreign maps remain Extender-owned. See [Workshop](docs/WORKSHOP.md) for workflows and implementation.

The load/save requester is also owned by Savegames. Its process-rooted managed hooks
capture choice availability before Vanilla hides the view. Per-request gates run before
preparation; cleanup includes partially throwing preparation. The local checkbox
preference is separate from forced display state and the file-specific load decision.
ExtendedData contributes Lord readiness and editor write decisions through the public
dialog registry and retains ownership of its map/trail data.

Versioned save data belongs to Savegames. APIShared owns the record format, the migration
order and the load window over Script Extender `ModSaveDataAPI`; consumers own their entries,
migration steps and when they apply loaded state. See [Save data](docs/SAVE_DATA.md).
The registry also owns internal Prepared-origin lifetimes, original-marker reads
and once-only enrolled capture bundles; callbacks remain outside its locks. These
are metadata/transport prerequisites, not native-world authority or an activated
consumer migration. The existing `PlayerViewSaveScope` writer remains the single
native critical-save entry. Its economy save owner independently restores and
releases selected checkpoints and distinguishes committed files from later
protection-cleanup faults. See the [save implementation contract](docs/SAVE_DATA.md#tracked-origins-and-enrolled-captures).

Native-site registration belongs to Core. Shared services remain the way to avoid
hook conflicts; the registry supplements them as a safeguard and diagnostic for hooks
APIShared does not cover yet. APIShared owns the registry, its overlap rules and the
registration of its own native sites at installation; consumers own their spans,
modes and their reaction to a refusal. A refusal identifies a conflict without
resolving it, and a recurring conflict becomes a shared service. The registry is
cooperative and adds nothing to hooked paths. See [Native sites](docs/NATIVE_SITES.md).

Tooltip contributions belong to Presentation/Tooltips. Presentation/BuildingTooltip
retains the compatible building-text adapter and selection contract. APIShared owns
shared presentation and registration; consumers own localized text, symbols,
activation and gameplay decisions. See the [tooltip guide](docs/TOOLTIPS.md). See the [catalog](docs/API_CATALOG.md#building-tooltip-contributions)
for the public entry point and integration documentation.

Shared paint sites belong to Presentation. APIShared owns one MonoMod hook per managed draw
method, installed at the first registration, the dispatch order and the claim protocol; consumers
own their art, renderer bindings and unit identity. See [Shared paint sites](docs/PAINT.md).

Buildings/EnemyProximity owns the shared category-query implementation and the
single subscription to the existing Script Extender event, not another live hook.
Ordered Override/Limit registrations separate shared mechanics from consumer
settings; block coordination remains independent of native-copy availability.
Simulation/PeaceTimeState reads validated mission state without a timer or event.
Both are prepared before native API publication can run consumer readiness
callbacks. See [enemy proximity](docs/ENEMY_PROXIMITY.md).

Buildings/State owns per-building value tables: one request Chore for all tables, one versioned
record per table and a fixed native layout. Presentation/BuildingPanel owns the single
`HUD_Buildings` section host and the open-building detection. Consumers own the meaning of the
values, their controls, texts and activation. See [building state](docs/BUILDING_STATE.md) and
[building panel sections](docs/BUILDING_PANELS.md).

Players owns the player-view identity, the original-spectator and eliminated-participant
views and spectator input control; consumers own their selection UI, activation and the
enforcement of observer command restrictions. See [player views and control](docs/PLAYER_CONTROL.md).

ModSettings and Savegames own mission settings preparation, personal persistence, presets
without SerpsModsHost and the load/save requester; consumers own their settings, sources and
authorization. See [mod settings integration](docs/MOD_SETTINGS.md).
