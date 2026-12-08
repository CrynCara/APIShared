# Effective world-mutation observations

`APIShared.WorldMutations.WorldMutationEvents` is a process-owned synchronous
observation broker available from APIShared 0.74.0. Consumers must declare that
minimum version before binding these types. It supplies effective native arguments and original-call
outcomes for construction, editor terrain operations, moat work and demolition.
It does not calculate affected tile envelopes, search units, authorize rescue,
or change game state. Those policies belong to consumers.

## Registration and availability

After APIShared's native initialization, check `AvailableSources`, then call
`TryRegister(ownerGuid, registrationId, observer, out reason, order, sources, enabled)`.
Registration is process-lifetime; use the optional nonthrowing `enabled` predicate
for logical activation. There is no replay, unregistration, background queue or
implicit UI dispatch. Registration fails before any source is available; requesting
a mask does not promise every bit initialized. Require the necessary source bits
explicitly, and recheck availability after mission/editor start.
The default set keeps the original source mask. Opt in to `UnitRemoval` separately.
A registration that watches only unit removals leaves other root adapters dormant.

Callbacks execute on the invoking simulation/editor thread. UI work must use a
separate supported UI scheduler. Order is numeric, owner GUID ordinal, then
registration ID ordinal. Registration changes become visible at the next batch.
Each observer's `TryBegin(context)` can return its own `IWorldMutationInvocation`.
Only that receipt receives `Complete(outcome)`, in reverse begin order. Observer,
enabled-predicate, receipt and reporter failures are isolated from the original;
one diagnostic per registration is attempted. Disabled observers receive no new
begin or batch publications; an already-created receipt still completes.

## Invocation and outer batch

`TryBegin` runs immediately before the **actual original**, after earlier hooks
have selected its effective arguments. It is not the SE public Pre event. For
construction, observation is inside the existing cost owner's final-original
wrapper, independent of cost-policy demand. No extra native entry hook competes
with the extender for those sources.

`WorldMutationCompletion` records `OriginalInvoked`, `OriginalReturned`, integral
`ReturnValue` and the original `Failure`. Normal return does not mean placement
succeeded. Exceptions propagate unchanged and originals are never retried.
For terminal building cleanup and explicitly selected unit removal,
`TryGetRemovedActor` additionally provides the prior global ID, slot, owner
and native type when the original clears that exact slot. The shared owner
reads the same manager and managed native-world generation under the engine
monitor before and after the original. Unavailable or overwritten slots give
no receipt. The mark-for-deletion building callback is a separate earlier
operation. Read the copied receipt in `Complete`, then revalidate the world
when applying queued work. Nested calls can witness the same cleared identity.
Consumers must handle repeats idempotently.

Each child has an invocation ID, parent invocation ID and outer batch ID. Mirror
siblings share the batch even though the extender runs them before public Pre.

`OnBatchCompleted` runs after the outer wrapper's Post/finally processing. For
AIV it encloses the entire native build-step original, including its cleanup and
tail call; nested build observations do not independently close that AIV batch.
The batch callback is supplied to every enabled registration in the batch snapshot.
A unit-removal root is delivered to registrations that explicitly include
`UnitRemoval`. A legacy-source wrapper called from that root retains its own
batch and publishes at its usual boundary. Unit removal nested in an existing legacy
batch joins it. If demand first becomes active after outer wrapper entry, a
single-original fallback can complete before the wrapper's public Post.
Consumers should ignore batches for which they accumulated no work.

**Batch completion is not general permission to mutate native state.** Calling
frames outside the observed function can still be active. In particular, a
moat-worker handler updates actor state after the dig/fill helper returns. Consumers
must establish their own permitted caller boundary, actor exclusions, pointer
freshness, geometry preconditions and game-mode authority before writing anything.
The generic API deliberately does not expose an executing actor ID: the native
current-unit context is not reliable for all fill callers, including Chore 41.

## World lifetime

`TryGetCurrentWorld(out sessionId, out worldGeneration)` returns false outside an
identified native world. Session is the central lifecycle attempt identity.
Generation also changes when native-world identity changes and on initialization,
mission retirement and multiplayer repair invalidation. During resync the world
is unavailable. IDs are process-local; do not synchronize them as peer identities.

Capture both IDs with delayed consumer work and discard stale work. The batch's
`IsCurrentWorld` must also be true. A current batch alone does not establish that
all pointers/units retained by a consumer remain valid. Raw addresses in contexts
are invocation-scoped opaque scalar values; never dereference them later.

## Sources and scalar argument order

`GetArgument` retains every effective scalar, including argument zero. These are
the real native/SE signatures, not a normalized region. Mapper and other domain
integers must be interpreted through the selected SDK enums.

| Source | Arguments in order |
| --- | --- |
| AivBuildStep | AIV context address, player ID, frame index, restricted, free build |
| BuildStructure | tile manager, player ID, X, Y, mapper, size, direction, remaining native flags |
| HumanWall | tile manager, player ID, X, Y, end X, end Y, mapper, remaining native flags |
| AiWall | tile manager, player ID, X, Y, mapper |
| EditorTileType | tile manager, brush size, center tile ID, center Y, a5, tile property, tile type, a8 |
| EditorTileTypeClear | tile manager, center tile ID, center Y, brush size |
| EditorHeightPreset | tile manager, center tile ID, center Y, brush size, height preset |
| EditorHeightRaise | tile manager, center tile ID, center Y, brush size, raise modifier |
| EditorHeightNumber | tile manager, center tile ID, center Y, brush size, signed short height |
| EditorHeightEven | tile manager, center tile ID, center Y, brush size |
| EditorDelete | tile manager, X, Y, brush size |
| MoatDig / MoatFill | tile manager, task slot |
| BuildingRemoval | building manager, terminal building ID |
| UnitRemoval | unit manager, unsigned terminal unit ID (opt in explicitly alongside `All` if needed) |
| WallRemoval | tile manager, player ID, tile ID |

Typed convenience properties select only applicable fields: `FrameIndex`, `X/Y`,
`EndX/EndY`, `Mapper`, `Size`, `Direction`, `TaskSlot`, `ObjectId`, `TileId`,
`PlayerId`, `NativeContextAddress`. Unavailable coordinates use -1, task/object/
player IDs use zero. `Size` is not a guaranteed complete mutation envelope.
CastlePlanner or other earlier handlers can affect effective arguments and final
building direction; consumers must inspect the created compound where needed.

## Native ownership and compatibility

Managed adapters decorate the extender's existing Original delegate and outer
wrapper with permanent, rooted IL hooks. Human construction and terminal building
and unit removal share the existing `HumanConstructionRuntime` final-original owner.
Other entry detours are not installed for these sources. All seven editor root
wrappers own their batches. APIShared locates each brush's effective Original call
in its wrapper or reachable helper delegates, including mirrored calls.

Only the previously unowned dig/fill helpers require native hooks. They use the
audited native DLL hash, full pristine function hashes, bounded Indirect backend
scans, exact whole-instruction six/ten-byte entries, native-site claims, live
foreign-patch guards and permanent publication. Entries are revalidated at mission
and editor start. A changed entry disables its source and logs an error; no
published hook is removed or rewritten. An independent foreign hook beginning
exactly at the audited continuation boundary remains allowed.

Unknown native hashes and incompatible managed IL fail affected sources closed.
Fixes' unrelated keep-mounted-unit rescue remains owned by Fixes. The broker does
not replace foreign settings or repairs. Observation does not grant multiplayer
mutation authority; consumers must separately establish deterministic/repair-safe
behavior and enforce their permitted game modes.

Without active demand, no context, receipt, argument array, reflection invocation
or TLS dictionary is created per call. Generated typed delegates call their
original directly. Active work scales with mutation invocations and interested
observers, not the total number of units or map tiles.


## Observing terrain cell edits

[`TerrainCellEditBroker`](../src/World/TerrainCellEditBroker.cs) reports each cell that the native
tile-type brush (`Paint`) or clear brush (`Clear`) actually wrote, after the brush's own rejection tests.
The brush events of the Script Extender describe brush inputs instead; this broker reports the edited
cells. The payload `TerrainCellEdit` carries `Kind`, `TileId`, `Y` and `X` (derived from the tile ID and
`Y`, or -1 when unavailable).

Register on the Unity thread. The first registration installs the shared native sites and must happen
during LibraryLoaded, before the first mission starts. Registration returns false with a reason when the
image is not the audited one, the window is closed, or another owner holds one of the spans. Registrations
start disabled; enable them through the returned handle.

Each registration supplies `beforeWrite`, `afterObservedWrite` or both. `beforeWrite` runs before the
observed native store and `afterObservedWrite` after it, before the brush continues:

| Kind | Observed store | Not yet written in either phase |
| --- | --- | --- |
| `Paint` | the cell's logic-flag update (`0x7082E`) | the cell's terrain byte, stored right after |
| `Clear` | the cell's clear-byte write (`0x7AFF0`) | nothing; the tile refresh follows both phases |

Within a phase, observers run by
ascending order, then ordinal owner and ID. Callbacks are synchronous on the native caller's thread and
read-only: there is no veto, replay or mutation. An edit made from an observer is not observed again.
Do not block, call Unity APIs or edit terrain from an observer.

The broker owns only these two writes. Other native terrain sites, such as moat history writers, keep
their existing owners.
## Offline verification and remaining game validation

The production registry is source-linked into `Core.Tests.WorldMutationTests`:
private receipts, nested/sibling batching, ordering, original failure, hostile
callbacks/reporters, world identity invalidation and zero-allocation dormant calls.
`WorldMutationWrapperTests` transforms/JITs actual installed extender wrappers and
mirror closures, and executes the production original/scope adapter across
Mirror→Pre→Original→Post, wrapper failure and original failure.
`WorldMutationNativeTests` verifies full canonical moat bodies and instruction
boundaries, then exercises the production native backend policy with both exact
entry prefixes in private executable fixtures. No game hooks are initialized.

These checks do not establish in-game placement, tile-envelope completeness,
rescue correctness, caller-frame write safety, multiplayer determinism or repaired
world behavior. Those require separate consumer audits and controlled game tests.
