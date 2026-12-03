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
