# Native compatibility

The runtime's current reference native SHA-256 is
`FBCB93195FC7EFCA9BDAC5204852EFDD76F9818F59A6711750D77C9CEF2831E2`.
The authoritative supported hash, function hashes, bytes, addresses and layouts are
the runtime catalogs. This document explains their purpose; it does not override them.

## Ownership and validation

| Service | Native contract / owner |
|---|---|
| Building repair | Validated native callable functions; no competing detour |
| Gatehouse distance/timing/automation | APIShared owns the coordinated intervals in the shared gatehouse functions |
| AIV build-step observation | APIShared owns the detour at reference RVA `0x51790` |
| HUD and recruitment | Shared managed/native presentation hooks and registration brokers |
| Paint sites (managed draw methods) | One APIShared MonoMod hook per method from the first registration; composes with MonoMod and HarmonyX hooks, refuses an entry redirected outside MonoMod ([Shared paint sites](PAINT.md#installation-guard)) |
| Market buy/sell queries | APIShared owns reference RVAs `0xCEB10` and `0xCEB90`; fixed-image validation and NativeX64 Indirect detours |
| Additional route preferences | Managed Pre/Post registration; native command hooks belong to the participating publisher |
| Assassin selection | Script Extender owns its function detour; APIShared uses its audited integration points |

Every native site APIShared installs or validates for these services is registered
under `APIShared_Serp` in the public [native-site registry](NATIVE_SITES.md) when the
service installs it; the spans are listed there and built in
`src/Core/NativeSites/ApiSharedNativeSites.cs`. A conflict with another owner's earlier
registration fails that service closed like an occupied entry.

Capability failures remain independent. Hash-bound catalogs, live-byte validation
and the existing unique-pattern resolution policy determine support. Resolvers that
already require the supported hash accept a pattern match at its audited reference
RVA without rescanning the mapped image (`CompiledBytePattern.FindUniqueAtReference`;
the full scan proved uniqueness for that hash and costs about 70 ms at startup); any
other bytes keep the full unique scan. A pattern
match is not permission to bypass function, layout, overlap or backend validation.
Game or Extender version numbers alone are not evidence of native compatibility.

### Foreign patches

The site registry only sees owners that register. Before APIShared writes a hook or
CALL-site patch into CrusaderDE.dll, it compares the live bytes of the span the backend
will overwrite with the Script Extender's load snapshot (`CrusaderLibraryLoadContext.Region`).
A difference inside the span is a patch of the Extender or another mod: that service
stays Vanilla and an Error names the feature, RVA, expected and live bytes and, for a
`jmp rel32`/`jmp [rip+disp32]`, its target module. A foreign patch directly before or
behind the span is allowed and not reported (mostly APIShared's own neighbouring hooks). After publication APIShared
records each span's bytes and compares them again at every mission and editor start;
a later overwrite by a mod loaded afterwards is logged once per change as an Error
(`NATIVE_FOREIGN_PATCH_LATE`). APIShared never rewrites or undoes a published span.
Implementation: `src/Core/Internal/Native/NativeForeignPatchGuard.cs`.

## Hook backend contracts

The single audited exception is the [Fixes wheat-sale startup correction](FIXES_COMPATIBILITY.md):
one validated displacement byte for the legacy prefix, or one fully validated
prefix replacement for the division variant, during synchronous pre-game
initialization under the engine lock. The user-authorized extension of 2026-10-26
retains the allocation, native entry, displaced code and return. It permits no
general repatching, later retry or teardown undo.

Managed IL hooks and Harmony transpilers of APIShared run through
`SafeIlHook` and `SafeTranspiler`. MonoMod reruns every manipulator of a method
on each patch change of that method, so one throwing manipulator would remove
all IL edits and Harmony patches of it. The guards roll back a failed edit,
report it, and keep every other patch. A guard's first application that fails
removes only that unpublished candidate.

Published hooks remain installed for the process lifetime. Activation changes are
logical gates; inactive callbacks preserve the original behavior. Installation
rollback is limited to a prepared candidate before the first patch activation attempt.
An activation attempt is irreversible even when it throws: the backend may already
have made executable code reachable. Installation success is not the publication boundary.

A native call can enter a detour as soon as its patch is written, while RedBird's
default commit attaches the detour handles only after writing every patch. Detours
whose callbacks read a handle or its original therefore commit with
`InstallOnCommit = false`, publish that handle, and only then write their patches
through `NativeHookPublication.Enable` (issue #28). Before the first activation
attempt, a shared publication state permanently roots the transaction, handles and
callback owner. A later activation or validation failure stops installation without
disabling, disposing or unpublishing anything, and retains the native-site claims.
Only a candidate that has never attempted activation may be disposed and release
its claims. Full feature readiness follows all patch writes and post-write checks;
until then, and after failure, callbacks preserve the original path. Subsequent
requests report the retained failure instead of retrying a partial installation.
Gate-routing providers must retain their supplied buffers even when installation
throws; published callbacks may still access them for the rest of the process.

RedBird's NativeX64 detour backend suspends every other process thread around each
patch (about 60 ms per detour). APIShared-owned detours skip that suspension only
inside `NativeStartupPatchWindow`: the synchronous run that raises
`CrusaderLibrary.LibraryLoaded`, on the thread that started APIShared's handler,
until the next Unity main-thread turn. This covers APIShared's own startup detours
and shared detours that consumers request from their own `LibraryLoaded` handlers.
No simulation, AI, pathing, market or unit-speech code has run at that point, and
the Script Extender writes its own detours there without suspension. Every other
installation keeps suspension; scheme, jump and chaining options never change.

APIShared prepares RedBird's Windows thread-patch imports once per process
during managed startup, covering later hooks that use thread suspension.
It resolves the imports and warms the wrappers used while peers are suspended
with calls that leave thread and memory state untouched. This avoids first-use
wrapper setup inside the suspended region. An unavailable or incompatible
import is logged and startup continues. The log confirms whether preparation
completed. It does not establish that every suspend-related hang is prevented
under Unity Mono.

RedBird inline-hook size is a minimum: actual displacement is instruction-aligned
and can exceed the requested size. Function detours have a separate scheme-dependent
contract. Validate the real backend, complete displaced range, incoming branches,
continuation and ABI before publishing. Context register masks must preserve live
registers; SIMD state and flags need separate verification. Do not assume a context
wrapper preserves the original flags. Keep assembler labels valid and decode emitted
stubs, not only their intended pseudo-code. APIShared's purely native inline stubs share
these checks (length probe, expected stub, installed jump and padding) and their
claim/prepare/publish/rollback steps through `Core/Internal/Native/NativeInlineStub` and
`NativeInlineStubGroup`; each owner keeps its own check order and diagnostics.

The gatehouse centered-distance replacement uses the signed begin tile and
the audited square grid size. Each axis uses begin * 8 + size * 4 in unit world
coordinates, where tile centers are at tile * 8 + 4. The engine selects the access coordinates
independently, and they can move around the footprint. The stub loads both unit
coordinates before the first `cdq` overwrites the unit offset. Timing and
automation share coordinated ranges. Backend tests execute the production stubs
with the audited native layout and verify their Vanilla paths.

Market queries validate each complete 31-byte function before installation. Only
the audited image and NativeX64 Indirect schema are accepted: six patch bytes
displace ten instruction-aligned bytes. Validation checks the target, patch form,
pointer slot, hook entry and trampoline continuation before feature readiness. These
post-write checks cannot authorize rollback. Unknown
images or occupied entries fail closed. The helpers serve AI affordability, trade
execution and ally valuations; replacements must preserve consistent policy across
those callers. See [market query semantics](API_CATALOG.md#native-market-price-queries).

## Inspecting managed dependencies

The [bounded assembly metadata tool](../tools/AssemblyMetadata/README.md) reads
hash-pinned managed PE bytes with exact type/method selection and complete IL,
locals, field signatures, metadata tokens and exception regions. It requires no
game installation, loads or executes no target assembly, refuses dependency
resolution and fails rather than truncating reports that exceed its limits.
Use the actual input SHA-256 and fresh JSON output as audit evidence. It is a
new developer tool, with no runtime-plugin API or behavior changes; metadata
inspection does not establish hook safety, native compatibility or gameplay
acceptance. The tool guide owns its CLI, schema, resource bounds and tests.
## Updating support

1. Identify the actual installed native image and Extender/backend versions.
2. Audit the complete affected feature flow, including validation, incoming edges,
   displaced instructions, register/flag use and fallback behavior.
3. Compare real managed/interop visibility, field types, offsets and native strides.
   Publicized assemblies are not proof of runtime access.
4. Check overlapping hooks, particularly Script Extender and
   [Fixes](https://gitlab.com/rawra-stronghold-crusader/shcde-fixes).
5. Update catalogs and behavior/byte/backend tests together; retain fail-closed
   behavior for unsupported contracts. Registered site spans follow the service
   constants; update the expected spans in `VerifyApiSharedSiteCatalog` with them.
6. Run local integration tests and game acceptance for the affected service.

`tools/Validation/Verify-Interop.ps1` verifies consumed installed layouts;
`tests/APISharedTests` contains native transactions, byte generation and backend
fixtures. UI/session doubles and synthetic memory are not gameplay acceptance.
Relevant gameplay checks include startup cleanup, map transitions, save/load,
host/client synchronization, gatehouse orientations and cooperating route-search publishers.

Audio owns coordinated native source-capture entries and managed playback
interception. See [bridge validation](AUDIO.md#native-bridge-validation) for the
specific backend contract and [UpdateToNewDLL](../UpdateToNewDLL.md) for hashes,
addresses and the feature update checklist.

## Paired AI market observations

`AiMarketEvents` owns the complete entries `3EC90/6`, `40740/12`,
`29650/10` and `29700/9` on the audited image. These are purchase selection,
recruitment demand generation, actual purchase and actual sale respectively.
It does not hook controller `3F270`, which is modified by Fixes, or the shared
price and sale-policy interiors. Both diagnostic consumers register with this
owner; neither may install a second entry detour.

The sale entry includes `TEST R9D,R9D; JS 2979F`. Preparation and publication
validate the actual installed backend's relocated conditional destination,
fallthrough continuation, pointer slot, padding and displaced span. The other
three prologues replay equivalent non-RIP instructions; redundant REX prefixes may
be normalized by the backend, so validation compares decoded instruction meaning.
All handles acquire originals
before the first patch, and publication permanently roots partial failures.

Callback pairs preserve individual tokens through nested operations and logical
disabling. An immutable observer snapshot and bounded stack-local tokens avoid
managed allocation and shared-depth overflow. Native arguments, result and
exception remain unchanged; completed callback pairs do not prove trade success.
The process-local invocation identity is diagnostic only, never network state.
`AiMarketEventsTests` executes all four real displaced entries on private native
fixtures, both sale branches, nested tokens, callback failure, disable-in-flight
and original exceptions. It does not prove the complete game's economy behavior.

## Local startup protection switches

APIShared Mod Options has a **Native crash protection** section below the existing
Workshop controls. Keep these fixes enabled; disable one only when investigating
faulty mod code and ruling out that correction as the cause. The preferences are
local BepInEx startup settings, not mission presets, synchronized host options or
savegame settings. Changes are blocked while a mission is active and only affect
the next process. The page shows when a restart is pending.

Since 0.88.4, `[NativeFixes] EnableRegionSearchCapacityProtection` in
`BepInEx/config/APIShared_Serp.cfg` defaults to `true`. A startup snapshot is taken
before native-library initialization. `false` skips the installer for both native
region-search FIFO capacity hooks entirely. No span is claimed or patched by that
fix in this process, and no consumer can re-enable it. Editing the checkbox never
unpatches or reinstalls a published hook. APIShared 0.88.3's default protected
behavior is retained when the new preference is absent or enabled.

This protection is independent of Pathfinding, slotless ladders, and
BugfixesAndQoL's own activation settings. BugfixesAndQoL documents it as a general
Vanilla crash fix; the only control is the central APIShared startup preference.
The algorithm, native admission and small-search passthrough remain unchanged by
the addition of this switch. See the [native update contract](../UpdateToNewDLL.md#native-region-search-fifo-capacity-repair).
