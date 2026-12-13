# Exact troop variant identities

`ModApiClient.UnitIdentities` supplies owner-bound identities for variants carried
by existing native units. It creates no native unit type, sprite, troop, purchase,
command or recruitment rule. Register during Unity startup after `WhenReady`,
before the first world is loaded. Every simulation peer must register the same
owner GUID, variant IDs and native carriers unconditionally.

```csharp
if (!client.UnitIdentities.TryRegisterVariant("ranger", (int)eChimps.CHIMP_TYPE_ARCHER,
    out var ranger, out string reason)) Log(reason);
// From your own proven native placement/purchase receipt, while holding the engine monitor:
if (!ranger.TryMark(unitId, capturedGlobalId, out reason)) Log(reason);
```

IDs are ordinal owner-local well-formed UTF-16 text, 1–128 nonblank code units. The numeric carrier
is an existing native type in 0–65535; it does not allocate a new native slot.
Duplicate owner/variant registrations are rejected. Definitions and callbacks
live for the process. Acquiring the client installs nothing; the first valid
registration starts the existing lifecycle, archive and native-tick observers.
The service adds no native hook and scans only marked slots.

## Exact identity and ownership

Marking validates a positive slot, nonzero **unsigned** GlobalId, Vanilla combat
liveness and the native carrier. The slot alone never identifies a unit. A repeat
of the same mark succeeds; another variant cannot replace it or remove it. A
conflict returns a reason naming the holding owner and variant. Registration order
is not a replacement policy: only an admitted deterministic simulation operation
can claim a concrete unit. Origins, appearance cycles, stats, loadout state and
other harmless metadata stay in each consumer's record and reserve no identity.

A paid recruit may still be a peasant when its native purchase returns. Marking
accepts that exact peasant only when `r_TransformIntoUnitOfType` already targets
the registered carrier. `IsPendingRecruitment` distinguishes that state. It
continues through save/load and final recruitment. The service does not establish
that gold/materials were charged or that a particular purchase created the unit.
The consuming recruitment adapter must supply that proof.

Death, slot reuse and an incompatible carrier/assignment/disband retire the mark
at marked-only reconciliation. No mark is removed merely because a delete request
was issued; a still-live exact unit retains it. Owner capture alone does not
rewrite variant ownership. A mod implementing a transformation decides whether
its old identity ends and explicitly marks its replacement. There is no automatic
transfer of another owner's identity or state.

### Check identity capacity before a purchase

Use `variant.MarkAfter(acquire, out reason)` when a synchronous placement or purchase
determines the exact unit slot. The service reserves one complete row and its
encoded bytes before invoking your acquisition. Nested acquisitions and ordinary marks
honor that reservation. It remains private until a verified exact unit is marked.

The callback may perform one independently authorized operation and must return its
verified one-based slot and unsigned GlobalId. Run it while continuously holding the
engine monitor, under the same mutation context as `TryMark`. Keep the callback
synchronous. Leave save/load, mission changes, work dispatch, and game-loop pumping
outside it.

- `NotInvoked` means admission refused the callback.
- `NoVerifiedReceipt` means the callback ran and did not report a verified unit.
- `IdentityRejected` means it reported a unit whose identity could not be marked.
- `Marked` means the requested exact identity is now registered.

The reservation ends on every exit, including exceptions, which propagate to the
caller. A world replacement retires its reservations immediately. Native payment,
compensation, and reconciliation of an uncertain outcome remain the caller's
responsibility. Reconcile uncertain effects before retrying the purchase.

## Context and presentation

`TryMark` and `TryUnmark` require the **already held actual engine monitor** and
a confirmed, known native world. In real multiplayer they also require an existing
shared native-tick or authenticated-Chore mutation scope. Taking the monitor on a
local UI thread is insufficient in multiplayer. Use identical deterministic
callbacks/settings on every peer; the service does not synchronize arbitrary calls,
validate purchases, grant player control or send Chores. Offline/editor callers
may mark from a native/editor operation while holding the monitor. `TryMark` also
returns false if its native unit probe invalidates or replaces that admitted world,
before publishing a new mark or a pending-state change.

`TryGetLive` first applies staged data belonging to the current native world,
then revalidates the native identity under the caller's engine monitor. It is the
query for simulation decisions and grants no action authority.
`TryGet` reads an immutable published snapshot for presentation without locks,
allocations or native access. It needs the caller's independently observed slot
and GlobalId. Publication follows mutations and native-tick reconciliation; a
snapshot can be stale until the next tick and is never simulation authority.
`IsCurrentWorldReady` is a lock-free, nonmutating readiness query, true also for a
valid empty world. An earlier NativeLoaded observer may see false before the
identity observer applies restoration. Check readiness and use a later observer or
native tick for presentation; an engine-protected `TryGetLive` can apply the staged
restore immediately. A false `TryGet` can mean pending/unreadable restoration as
well as no matching identity.

World invalidation makes new queries fail immediately, including paused/loading
intervals. `GetMembers` returns a retainable read-only list ordered by slot;
previously returned lists remain point-in-time values after a world ends.

Stable reads and unchanged reconciliation allocate nothing after warm-up. Changes
publish fresh immutable views, so results that consumers retain are never recycled.
One mark, unmark or pending change copies only fixed 128-slot pages (the slot map
and its variant's member set), so its cost does not grow with the number of marks.
Binding a world, restoring a save and reconciling more than 32 changes in one tick
rebuild the view once. There is no position/facing,
AI-state or general unit-table snapshot in this API.

## Naming another mod's troops

`UnitCatalog` is a read-only, cross-owner view of every registration, for mods that
configure other mods' troops (balance tables, AI files, user interfaces) without a
code change per troop. Nothing in it mutates.

- `UnitCatalog.KeyOf(ownerGuid, variantId)` is the canonical text key: both parts
  percent-encoded (UTF-8; letters, digits and `-._~` unchanged) and joined by `:`.
  Usual IDs keep their plain form, `mod.guid:mamluk`; IDs containing `:` or spaces
  still get a key of their own.
- `UnitCatalog.TryFind(ownerGuid, variantId, out entry)` is the exact lookup for code.
- `UnitCatalog.TryResolve(name, out entry, out reason)` is for text written by people.
  The exact canonical key always resolves. A bare variant ID (trimmed,
  case-insensitive) resolves only while exactly one mod registered it. When two mods
  use the same ID, it is refused with a reason that lists every full key. Persist the
  full key, so installing or removing a mod cannot rebind a saved setting.
- `UnitCatalog.TryGet` and `TryGetLive` read any owner's mark through the same path
  as `UnitIdentityClient`, with the same world, GlobalId and monitor checks.

Mods register during startup and may be absent. Keep unresolved names, resolve again
when `UnitCatalog.Count` changes, and log each refusal once. See the
[compiled example](../examples/ThirdPartyMod/UnitCatalogExample.cs).

## Save and load

One `VersionedSaveData` record, `APIShared.UnitIdentities.v1`, holds all owners with
scope `SaveGamesAndMaps` and `SimulationRelevant = true`. Editor variants therefore
travel with authored maps. Canonical bytes contain stable owner/variant text,
native carrier, slot and UInt32 GlobalId, sorted independently of registration and
marking order. No process registration index is persisted. The record is bounded
to 16,384 rows and a 1 MiB payload. Exact UTF-8 wire cost, including dormant rows,
is reserved before accepting a mark, so an accepted set remains savable. Unknown
envelope entries follow the existing
versioned-save preservation contract.

`Prepared` decodes complete private candidates without native world reads. After
a successful native load publishes its world identity, `NativeLoaded` (or Start)
validates each candidate against that loaded world's exact unit and carrier/pending
recruitment evidence before exposing it. Dead/stale rows are dropped. Unknown
owner/variant rows remain dormant exclusive reservations, are not returned by
queries, and are written back while their exact native identity remains valid.
This preserves an absent mod's identity without inventing behavior for it.

Preparation is tied to the active session and native-world token. An earlier
NativeLoaded observer's protected live read, mark, removal or save consumes the staged restore first;
later lifecycle delivery cannot overwrite it. Queued stale notifications from a
reentrant replacement cannot erase the new world's prepared rows.

BeforeLoad/end retire the previous world. `NoRecord` and `OutOfScope` restore an
empty set, preventing identity leakage between worlds with reused slots/GlobalIds.
Save capture checks the exact native-world token before and after reconciliation
and encoding, and again before writing; an invalidated world returns no replacement
payload. Malformed loads never partly apply. Unreadable/newer records disable identity
mutation/exposure for that load and retain original bytes through VersionedSaveData.
The service cannot veto a game load; consumers whose simulation requires identity
must gate their own feature if identity registration/restoration is unavailable.

The multiplayer load comparison reports differing copies of the saved identity
record. During a native multiplayer resync, APIShared separately captures the
host's still-valid marks without changing the live registry. It compares variant
catalogs and verifies each host mark against the repaired slot, GlobalId, carrier,
and pending recruitment state. The fully prepared registry and its immutable
lookup view are published together before simulation resumes. Unregistered variants
remain dormant. A matching unreadable or newer record leaves the service
dormant on both peers and preserves their local archive bytes. A dormant peer
cannot publish an active host registry. Live queries and mutations pause during
repair, with an exception for an authenticated Chore already selected for
execution when repair begins. The late host capture includes its marks.
Multiplayer mutations require the shared repair provider to be available.

Existing Byzantine/Ranger save formats are untouched. A consumer migration must
explicitly validate and mark its own legacy identities at a permitted post-load
boundary; no legacy record is guessed.

## Verification boundary

`Core.Tests.UnitIdentityTests` exercises the actual registry/codec using a native
reader boundary: unsigned identities, conflicts, paid pending recruits, world
replacement, canceled deletion, dormant records, canonical bytes, malformed loads
and zero-allocation reads. Repair coverage checks stale slots, divergent recruitment
state and catalog mismatches before commit, plus immutable views and pure capture.
A randomized test compares incremental publication with an
independent model, including retained member lists. A scaling test bounds the
allocation of one mark: in a Debug .NET 10 test run (BelowNormal priority, not Unity or
Mono) one mark/unmark took about 1 µs and 9 KB with 200 or 4,000 existing marks,
against about 125 µs/68 KB and 946 µs/855 KB for the previous full rebuild.
Installed interop validation pins the pending-carrier
field at offset 710, width 2, within the 1168-byte packed SE unit view. These checks
do not establish in-game rendering, purchase correctness or two-peer determinism.
