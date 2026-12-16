# Pathfinding rules for mods

APIShared does not search routes itself. It offers passive contracts through which a mod states
movement rules, and route engines in other mods (route providers) apply them. Without such an
engine a rule has no effect, and Vanilla's own searches and move commands are never changed by a
rule. This guide shows which contract fits which rule; each contract's details stay at its source
and in the [API catalog](API_CATALOG.md).

## Which contract for which rule

| Rule a mod wants | Contract | Consumer side | Engines that apply it |
|---|---|---|---|
| Avoid tiles (fire, hazards), close areas, add entry costs | [`RouteTileRules`](../src/Pathfinding/Routes/RouteTileRules.cs) | `TryRegister`, then `Set`/`Clear` of `Forbidden` or `Penalty` (1..255 ground steps) per tile and player mask | Route providers that read the effects and the change journal (for example a moat-routing core's masks and edge costs). |
| React to rules that appear after a move was planned (fire on a route already walked) | [`RouteReplanPolicy`](../src/Pathfinding/Routes/RouteTileRules.cs) on a rule set | trigger distance, allowed detour in percent and minimum steps, maximum wait | Providers that watch remaining routes; the unit keeps its order and target. |
| Prefer or avoid moat crossings, change ground versus moat edge costs of a weighted search | [`RouteSearchEvents`](../src/Pathfinding/Routes/RouteSearchContracts.cs) | Pre callback adjusts `GroundEdgeCost`/`MoatEdgeCost` or skips the additional search | Publishers of additional weighted searches (moat-aware movement). |
| Allow or deny gates (own, allied, captured) per player | [`GateAccessRules`](../src/Pathfinding/GateRoutes/GateAccessRules.cs), [guide](GATE_ROUTING.md) | `Allow`/`Deny`/`Unchanged` per gate query, `Invalidate` after own data changes | Gate routing providers while publishing player masks. |
| Wall climbing and weighted Assassin routes | [`AssassinPathAPI`](../src/Pathfinding/Assassin/AssassinPathAPI.cs) | one registered weighted builder (sole owner), reconstruction and gatehouse-climb policy flags | The registered builder; APIShared owns the native sites. |

Combine contracts freely: a fire mod registers tile penalties with a replan policy; a siege mod can
additionally deny gates. Each contract documents its own combination rule (for tile rules: Forbidden
wins, otherwise the largest penalty).

## Rules for rule consumers

- Call every contract on the simulation thread and derive rule data only from deterministic game
  state. Rules shape gameplay routes, so all multiplayer peers need the same rule mods and settings.
- Rules only restrict or penalize: they never allow a transition the game forbids and never change
  unit speed. A unit standing on a forbidden tile may still leave it.
- Clear map-bound rules at a map change (for example `RouteTileRuleSet.ClearAll`).
- Keep rule updates incremental; engines follow change journals and versions instead of re-reading
  everything.

## Is an engine active?

`RouteEngineInfo.IsActive`, `OwnerGuid` and `Features` tell a rule mod whether an engine currently applies which rule contracts, for example for an option text or a log line. Rules stay valid without an engine. An engine reports with `TryReport` before a mission loads and withdraws with `Clear`; a second owner is refused while another reports.

## Rules for route engines

- Read rules cheaply when none exist (`RouteTileRules.HasRules`, `HasReplanRules`) and follow
  changes through journals and versions.
- Keep Vanilla's search and move commands available as the fallback for everything the engine cannot
  answer; a rule must never make an otherwise valid Vanilla command fail silently.
- Apply rules to every route the engine publishes, including later live checks of a route.

## Reading an actor's movement rules

Use `UnitPathTraits.TryRead` under the engine monitor with the unit's slot and
global identity. The copied result includes the search profile, the current
connection mode, type permissions, surface class and the current base delay.
It describes the actor at that boundary. It grants no route, reservation or
continued unit lifetime. `MovementSurfaceRules` evaluates the shared search
and next-step predicates from copied tile data, including the native stockpile
and building-whitelist distinctions. A permitted surface still needs any
applicable detailed route and transition checks.

## Asking whether a place is reachable

Rules change routes; a mod that only needs to know whether a unit could walk somewhere uses
[`PathReachability`](../src/Pathfinding/Reachability/PathReachability.cs). It asks Vanilla's
player-aware path connection layers, the coarse component graph the game consults before it plans
a route, so own gates, enemy gates and the connection classes of the mode (for example ladders)
count as Vanilla counts them.

- `FromUnitToUnit`, `FromUnitToTile` use the unit's controlling player and live connection mode;
  `BetweenTiles` and `BetweenComponents` take them explicitly. `TryGetComponent` reads a tile's
  component for callers that cache.
- `Unreachable` is a reliable negative. `Connected` only says the components are linked; Vanilla's
  movement order still decides the detailed route, which can fail for local obstacles.
  `Unknown` means no answer (invalid input, dead unit, outside the map); treat it as "do not decide".
- Call it on the simulation thread. The native query updates Vanilla's own query bookkeeping, so in
  multiplayer use it only for decisions every peer computes identically, and never inside a native
  hook between a Vanilla query and Vanilla's use of its result. It keeps no cache; gates and buildings
  change the graph at any moment, so cache briefly and deterministically on the caller side.

## Transforming the native path-component result

Use [PclReachabilityBroker](../src/Pathfinding/Reachability/PclReachabilityBroker.cs)
for a call-site-sensitive transformation of an existing native query.
[PathReachability](../src/Pathfinding/Reachability/PathReachability.cs) remains the
API for a mod that only wants to ask a reachability question. The broker always
runs the original query first, including its native bookkeeping. Each transform
receives the original and the effective value so far. Return null to preserve
the current value, or return a valid replacement. CallOriginal explicitly runs
the owned Vanilla trampoline and requires a successful broker installation.

Register on the Unity thread during LibraryLoaded after APIShared. The returned
handle starts disabled. Enable it after the rest of the consumer has initialized.
Dispose it to remove it from future snapshots. A query already in flight can
finish with its captured registrations. Callbacks run synchronously on the query's
thread in ascending priority, owner GUID and registration ID order. A reentrant
query from a transform runs the original without another set of transforms.

Use `TryObserve` when a consumer needs the final broker result. Observers run
after every captured transform, regardless of their registration priority
relative to the transforms. Their `CurrentResult` is the same value the broker
returns. This does not account for decisions made later by the native caller or
an adapter's own cursor policy. A query reentered from an observer runs Vanilla.

`HasRegisteredForeignUnrestrictedTransform` is a process-lifetime check for
consumers whose cache proof assumes exclusive control of ordinary queries. A
foreign all-queries transform counts from its first registration, even when
disabled or disposed. Observers and transforms in the two boolean scopes do not count.

The native result can be a path-component ID. Use DispatcherBoolean for policies
that return only zero or one. This scope admits only eight audited direct boolean
calls in the native input dispatcher whose live CALL and result-consumer bytes
match the audit. It also admits the same cursor branch when APIShared's published
[effective gate cursor adapter](GATE_ROUTING.md#effective-cursor-decisions) forwards
the query and verifies the live continuation. The consumer must establish its own
conditions, such as the current selected units. Ordinary managed queries have no
dispatcher provenance. Keep any existing cursor decision after the effective result.

DispatcherCalleeBoolean is a separate opt-in scope for boolean calls made by
functions that only the input dispatcher calls. It never includes the eight
DispatcherBoolean calls; register once in each scope to cover both. Each site is
admitted only after its CALL, its result consumer and its invocation context are
audited, and the broker rechecks the CALL and consumer bytes like the dispatcher
calls. The first site is the acknowledgment check of the direct cursor move
stager. `IsDispatcherCalleeBoolean` marks these queries. The broker does not
inspect the stack: a hook on the enclosing function that runs its original keeps
the provenance, and a managed call of that function from elsewhere reaches the
same site. Establish your own conditions as for DispatcherBoolean.

Only apply an AllQueries transform when you understand the caller's result
domain. An effective result can depend on selection, invocation context and
active registrations. Region IDs and movement mode alone are insufficient cache
keys. Keep native-only cache proofs on explicit Vanilla queries. Handle any
legacy entry-owner conflict before enabling a consumer. Shared registration
refuses an occupied entry. See the
[native update contract](../UpdateToNewDLL.md#path-component-reachability-broker).

## Limits

- Rules affect only routes of engines that support the contract; with several engines, each states
  what it supports.
- A replan policy is a request: engines may check units in intervals, share one decision among the
  members of one group order and skip units whose route they cannot read.

## Observing the native tile refresh

Use [`TileRefreshBroker`](../src/Pathfinding/Reachability/TileRefreshBroker.cs) to invalidate
your own derived data when Vanilla returns from the tile-refresh helper. The callback receives
the two original integer coordinates, `tileY` and `tileId`. A refresh can occur without a
terrain change or a path-component rebuild. For an explicit component-generation refresh, see
[`PathComponentRefresh`](THIRD_PARTY_GUIDE.md#refreshing-path-components).

Declare a dependency on APIShared and register from `LibraryLoaded` on the Unity thread after
APIShared. The returned handle starts disabled. Enable it once other consumer initialization
has succeeded, or dispose it if that initialization fails. Disposal removes the registration
from future dispatches. Already captured callbacks on the native caller's thread may finish.
Observers are ordered by integer priority, ordinal owner GUID, then ordinal registration ID.
They run after the original, without thread dispatch or replay. Keep callbacks short and
deterministic, and restrict changes to consumer-owned data. Refreshes started inside an
observer run normally without another notification. Callers cannot veto a refresh.

Existing detour owners must remove their own tile-refresh detour when switching to the broker.
Registration fails if the shared entry is already occupied or differs from the audited native
image. Record the refusal and keep the feature dormant unless a legacy path can independently
establish exclusive ownership in that process. A pre-refresh observer must check that it can
read the same inputs after the refresh before migrating.

When no observers are enabled, a published native guard jumps straight to the original
trampoline. The registry publishes immutable enabled snapshots through activation changes.
See the [example](../examples/ThirdPartyMod/PathfindingReplacementExample.cs) and the
[native update contract](../UpdateToNewDLL.md#tile-refresh-observation).


### Optional ground portals

Use this publisher for a physically walkable boundary split across two native
ground components. Register under your mod GUID on the Unity thread. Publish
the complete list of directed packed-tile transitions under the game engine
monitor during the active mission. Submit both directions if both are
permitted. For a guarded transition include the gate building ID, global
identity and its reciprocal aperture tiles. Set bit 0 for neutral queries and
bits 1 through 8 for players. Update the publication with changes in physical
access or your mod's admission policy. APIShared verifies live reciprocal
edges, component generation, world identity and any supplied guard before use.

The service only supplements existing native rejections with a proved ground
route containing a published transition. Existing native portal IDs and
ladder-only queries retain their normal records and semantics. Publication
does not edit the movement grid. Subscribers remain responsible for their
terrain or admission policy, for invoking the full detailed movement probe,
and for synchronizing gameplay settings and transitions in multiplayer.

Clear a registration when it is no longer needed, or dispose it when the
publisher is retired. The service discards data at mission boundaries. A
failed native installation leaves the optional feature inactive.


#### Optional dry ladder continuation

A publisher can opt in through the overload of the transition publication method.
The engine uses a known physical ladder slot and keeps the original climb
registration and movement. A supplemental route must use a published transition
and include a live ladder that the actual unit can use. The route may include
the extra ground transition before or after its first ladder. Ladder-only modes,
wet starts and existing successful native routes retain their original results.

Callers that dry-run an actor can use the actor-specific read-only route query.
It remains a coarse proof. The actual probe should consume the verified ladder
selection and prove the ground prefix and continuation for that actor before
accepting the preview. Neither query reserves a participant slot.

This optional adapter is independently demand-gated. If its native entry
cannot be acquired, ordinary ground publications still work.

## Effective rules for marked units

Read `UnitPathTraits` under the simulation monitor for a validated live identity. Its
native unit type remains the carrier. The profile, connection permissions, mode,
surface class and movement delay follow the active variant. Use the same values
for previews, route admission and any cache key shared by multiple units. The
explicit route type is available from `GetEffectivePathfindingType`.

## Native commands and route output

Register on Unity during the native LibraryLoaded startup window. A registration
starts disabled. When your feature is ready, enable it logically using its
registration. Shared native entries stay installed for the life of the process.
With no active registrations they jump straight to the native trampoline.

`NativePlayerCommands.StageMove` sees local preparation.
`ExecuteMove` sees the synchronized move before the group flag changes.
`ExecuteTargetChore` sees the native transport handler, including its non-execution
phases. Use `TribeCommandEvents` to observe the accepted target order itself.
`AppendWaypoint` sees the native indexed write before it changes the group.
Mods own their gameplay policies, mode selection, synchronization and save data.

Call `Continue` with the request to run the rest of the chain synchronously.
Entries are ordered by order, owner GUID and registration ID. Omitting
`Continue` replaces the rest of the invocation. After an exception the broker
continues with the incoming arguments if the callback has yet to continue.
When the callback already continued, the downstream result is reused.
`ReplayOriginal` is for separately issued operations that deliberately
request the native implementation under the appropriate simulation lock.

`NativeRouteBuilds.Build` and `Reconstruct` use the same registration contract.
A route provider can publish directions with `TryPublishUnitPath` during its
callback and return the direction count. Each byte holds two steps, with the
first direction in the low nibble. A provider must prove that its path is
legal for the request and its current topology. The checked writer verifies
the live unit identity and output buffer. Existing advanced consumers can use
`NativeRouteOutput` after independently validating the layout, owner, buffer
and route. Keep any write and rollback in the same synchronous invocation.

## Shared obstacle and rally-point mechanics

These APIs require APIShared 0.90.0. Register native consumers on Unity during
LibraryLoaded and activate their registrations once their feature is ready.
Each native site has one process-lifetime owner on audited binaries.

- `NativeLadderLifecycle.Placement` wraps stock ladder installation and `ClimbTick`
  wraps the stock climb update. The climb manager is borrowed for the synchronous
  call. `LadderGeometry` copies validated endpoint and connection data for a live
  unit identity. Consumers choose who can climb and how to provide an alternative
  traversal.
- `NativeGateTopology.GateTransition` brackets native close, open and restore
  operations. `PortalRefresh` wraps the native portal rebuild. Check the request
  comes from the current world manager before accessing world data. Restore a
  temporary direction journal before the next gate transition, including after
  setting changes. Consumers decide gate admission and extra connection policy.
- `DrawbridgeTopology` uses a caller-supplied direction grid to cut or link edges,
  resolve deck landings and fit region IDs into an existing portal.
  `PathDirectionJournal` restores exact original tile values. Keep a journal
  scoped to a native search window and supply current terrain and identity checks.
- `RallyPointPlacement` relaxes the reachability check for flag placement while any
  registered owner requests it. Other placement checks and unit movement retain
  their normal rules. Use the same game and multiplayer authority as the rest of
  the feature when updating the request.
