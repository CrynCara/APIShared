# Script Extender fixes

APIShared corrects selected Script Extender and bundled-dependency defects automatically.
Consumers need no registration; this page describes what changes and which consumer
contracts follow from it.

**Contents**

- [Related replacements](#related-replacements)
- [Scope](#scope)
- [Save archive context](#save-archive-context)
- [Lord media and custom AI slots](#lord-media-and-custom-ai-slots)
- [Lord script diagnostics](#lord-script-diagnostics)
- [Lobby mismatch dialog](#lobby-mismatch-dialog)
- [Nested mod installation warning](#nested-mod-installation-warning)
- [Lobby start packets](#lobby-start-packets)
- [Popularity display](#popularity-display)
- [UU-ImGUI shutdown](#uu-imgui-shutdown)
- [Interpolation event reuse](#interpolation-event-reuse)
- [Hunter event unit ids](#hunter-event-unit-ids)
- [Projectile event IDs](#projectile-event-ids)
- [Configuration](#configuration)
- [Testing](#testing)


## Related replacements

For explicitly called alternatives, see
[Script Extender replacements](../src/ScriptExtenderReplacements/DOCUMENTATION.md).
That separate public area provides corrected pathfinding-table access with the
SE method signatures; migrate those calls explicitly rather than expecting an
automatic correction of existing SE calls.

## Scope

APIShared includes targeted corrections for Script Extender and bundled dependencies,
implemented in `src/ScriptExtenderFixes`. They work without SerpsMods or a consumer
registration. They do not replace the Extender and do not change existing public
APIShared capability contracts.

## Save archive context

The archive-context correction fixes the shared Script Extender context before mod
callbacks run. Synchronized native saves (including autosaves before the first manual
save) receive `SaveContext.IsSaveFile=true` and `IsMapEditorSave=false`.
Their `FilePath` is null: the Extender's retained path can still name the source map,
and the synchronized Chore does not supply a managed output filename. Consumers must
continue accepting an unavailable path, as specified by the Extender context contract.
Ordinary export saves and map/editor writes retain their original factory context
unless the framework explicitly queries the qualified early producer described
below. Trail templates retain their original factory transport. Multiplayer-save
loads use `bMultiplayerSave`; editor loads use
`LoadingEditorMap`, so their mod-data callbacks also receive the correct classification.
The correction adds no public API or save format. The corrected flags apply to every
handler, including third-party save-only records; use the explicit context scope rather
than assuming autosaves are maps. Multiplayer saves written by APIShared before 0.20.0
can contain only a handler's map record. They load with `IsSaveFile=true`; handlers
that branch on it should accept a map-format record from a save (for example, fall
back to the map interpretation when save-only fields are absent). Unsupported managed/native contracts log a failure and preserve the
original save path; they do not force record writes. See the native update contract
in [UpdateToNewDLL](../UpdateToNewDLL.md#synchronized-save-archive-context).

This preserves the existing modsettings policy: eligible saved host settings form
the selected base, then Trail author rules apply; personal/client values stay current.
A missing or invalid settings record forces the existing current-host fallback and
is reported as such, independently of the user's preferred checkbox state. Records
missing from such saves cannot be recovered.

### Internal early save context

The existing save-context owner can observe the Script Extender's managed normal/editor
producer before its native Original runs. Its optional binding validates the actual
UTF16 decoder, flag derivation, context setup, Original forwarding and exception
boundary together with the archive factory. It copies the already decoded logical
path only after `SetCurrentFileContext` succeeds. A missing or incompatible producer
disables this optional scope while the existing save/load and Trail corrections remain.

Only an explicit framework pre-capture query pins a detached value triple. The ensuing
first archive selection closes the query window before the original `SaveContext`
constructor, and uses the pinned values for that selection. Unqueried saves, later
handler-reentrant factory calls, legacy manager/editor side effects, Original arguments,
results and exceptions retain their existing behavior. This opt-in pinning intentionally
prevents mutable globals from changing the first queried save's transported context.
The synchronized-save policy still has priority and can be read late as a constant;
such a read does not reopen an early capture window.

Normal and Trail scopes share caller-thread producer ordering. A newer valid producer
supersedes its caller; invalid, awaiting, unidentified or closed top scopes mask outer
values and optional providers. Return or failure restores only the previous scope.
If either coupled managed edit later rolls back, this optional Normal scope becomes
unavailable for the remainder of the process. `SafeIlHook` cannot prove that another
hook's later code-generation or JIT failure published a usable final body.

This adds no public query, native permission, file-success receipt or save format.
The production critical writer does not open or enroll a capture through this reader;
ledger import, retirement and consumer migration remain separate operations.

## Lord media and custom AI slots

The Lord media correction shares APIShared's single process-lifetime managed hook on the internal
resolver `GameAIManagerAPI.TryGetVideoAndAudio` with packaged Lord presentation: packaged claims
answer first, then the correction, then the Script Extender. The hook needs the validated
signature; the correction additionally needs the audited output-initialization, registration
lookup and logging-only miss branch and stays inactive if they differ. Null/empty names and unregistered Lords return false
with empty outputs, quietly retaining the original game media paths. These are normal
for Vanilla Lords using a custom `.lordjson` AIC and for Vanilla-style custom packages
without `lordmeta.json`. A generic native AI slot does not imply custom media.
Registered Lords retain the original lookup, clip selection, subtitle effects, results
and exceptions; an omitted optional message category does not produce a new warning.

After managed mission initialization (including saves and editor starts), a separate
Unity-thread lifecycle observer checks occupied custom AI slots against Vanilla's
public Lord catalog and SE's registry. `SE_LORD_MEDIA` warns only when a used,
unambiguously identified package has `lordmeta.json` but is not registered. This can
happen because Vanilla accepts packages with valid AIC/AIV data independently of SE's
registration: an absent `info.json` prevents registration, and invalid SE metadata can
abort it without removing the Lord from Vanilla's catalog. Warnings identify the
display/internal names, all affected player slots and package folder, distinguish a
missing `info.json` from an otherwise unexplained registration failure, and suggest
checking the package and earlier registration messages. They do not assert missing
media files or successful fallback playback. Each package/cause is reported once per
session; a later map or save is checked afresh. Stale queued sessions are ignored.
Packages without SE metadata remain quiet. Video/audio files are not inspected.

Neither diagnosis nor logging affects the media callback; no file/UI access occurs
there. An incompatible resolver skips only this correction with an explanatory
installation warning and technical contract details. No consumer registration is
needed; this correction does not reconstruct lost Lord identities or recover media.

## Lord script diagnostics

The Lord script diagnostics in `ScriptExtenderFixes/LordScripts` only log. Script
Extender runs a custom Lord's `init.lua` per player slot by the slot's local Lord name,
only while its local `AllowScriptedLords` option is on, and checks only `NetworkMode: 1`
packages when a player joins a lobby. Once per real multiplayer match, APIShared logs
`SE_LORD_SCRIPTS` with every scripted Lord (player, package GUID and version,
NetworkMode, a short `init.lua` hash and the local option) so players' logs can be
compared, and a warning when a scripted Lord's package is client-side or unregistered,
or when scripts are disabled locally. Matches without scripted Lords log nothing.
Nothing is blocked, sent or changed; the Lord author is responsible for NetworkMode 1.

## Lobby mismatch dialog

The lobby mismatch correction in `ScriptExtenderFixes/LobbyMismatch` replaces only
the audited popup call inside SE's `GameNetworkAPI.RejectLobby`. It installs once
at managed startup, survives Unity's startup cleanup, and needs no consumer registration.
The original rejection, logging, exception boundary, Multiplayer overlay and OK callback
are retained. Changed signatures or popup-call structures skip this correction with an
explicit `SE_LOBBY_MISMATCH` warning; no other APIShared service is disabled.

The larger dialog shows at most two differences with bounded names and versions,
identifies the side missing a mod, and always points to the client's
`BepInEx\LogOutput.log`. Additional differences are announced in the dialog and
the complete detected list (names, GUIDs and both version states) is logged once per
rejected attempt, independently of development diagnostics. Diagnostic comparison
uses SE's lobby metadata, field length limits, asset-over-plugin precedence,
case-insensitive GUIDs, ordinal version matching and client-only exemptions.
SE owns the join decision. When SE rejects a join based on the aggregate hash,
the dialog shows the original reason and the log records zero per-mod differences.
The comparison also reports missing or invalid metadata and capture failures.
The original SE reason remains in the log and is shown when a complete comparison
is unavailable. The localized title "Different mods"
describes mod-list differences without claiming an incompatibility diagnosis. Text uses
the [APIShared catalogs](THIRD_PARTY_GUIDE.md#apishared-interface-language). Consumer lobby-chat warnings are not affected.

## Nested mod installation warning

BepInEx can load a plugin DLL from a nested directory such as
`BepInEx/plugins/plugins/ExampleMod`. The Script Extender discovers loose mod
manifests in the immediate children of `BepInEx/plugins`. A loaded plugin whose
manifest was not registered can therefore be treated as gameplay-affecting in
multiplayer even when its manifest declares a client-side mod.

After BepInEx has finished loading plugins, APIShared checks the loaded DLL
paths for matching nested manifests that the Extender did not register. It
logs each affected mod and its full directory under `NESTED_MOD_INSTALLATION`.
The main menu shows one warning per launch, after any open confirmation dialog
closes. The popup names the first affected folder and directs players to the log
for additional matches. Close the game, move each affected mod directory directly
under `BepInEx/plugins`, then restart. Registration of nested mods by the pack's
own host satisfies this check. The diagnostic reads the local installation and
leaves loading and multiplayer decisions to the Script Extender.

## Lobby start packets

The Extender drains gameplay channel 2 while the lobby is open to receive custom
mod packets. Its original lobby receiver releases early Vanilla packets without
passing them to Vanilla. A faster peer can already have sent the initial seed,
acknowledgement or saved-player mapping while the other peer is still loading.
Losing these one-shot packets can leave that peer on the connection screen.
This race also exists when players manually leave a match and load from a new
lobby; it does not require an in-game loading mod.

APIShared preserves these handshake packets at the existing Extender drain and
delivers them through Vanilla's normal message processor after this computer's
corresponding start has loaded its new participant list. The buffer belongs to
one authenticated map/save preparation and lobby, with bounded copied payloads
and sender checks. A failed or replaced attempt discards its buffer. Old player
objects and old lobby packets are not reused for another match.

This covers SDK-prepared lobby map/save starts. Direct in-mission restarts using
an existing source-mission approval retain their existing path. Vanilla's wire
packets contain no preparation token: buffering scopes already received packets,
but does not add a new wire identity for distinguishing an arbitrarily delayed
old packet from a new packet sent by the same peer.

Custom packets retain the original Extender path. This correction introduces no
second Steam receiver, changes no save eligibility or gameplay settings, and
does not force the simulation to start. Vanilla still owns its seed, player
remapping, acknowledgements and final synchronized start. Installation validates
the relevant managed IL and member contracts; an unsupported contract logs a
failure and leaves that correction inactive. Hooks remain installed until process
exit. A game restart is required after updating the package.

## Popularity display

The separate world-popup correction keeps the campfire's floating mask consistent
with its displayed popularity snapshot: red below 40, neutral from 40 through 59,
and green from 60. Vanilla initializes the mask before installing the new number,
then caches that first mask in a Unity sprite child. APIShared normalizes only the
popularity popup's mask argument before that cache is created. Other floating
icons, digits, simulation state and player identities retain their original paths.
This permanent managed hook validates the loaded public method and its IL argument
mapping; the native thresholds are hash-bound. It requires no consumer registration.

The popularity display correction reads the 41 direct SE popularity modifiers after
successful `GuiChecks` execution during an active mission. It automatically replaces
only contributions whose effective SE value differs from Vanilla, including values
set by third-party mods. It updates report/building text, totals and direction icons;
it never changes simulation data, current popularity, SE stacks or building identity.
No consumer registration, new setting or network packet is needed. Restoring a SE
value to Vanilla automatically removes that correction. In particular, the existing
zero-population Vanilla report discrepancy stays untouched when its SE value is Vanilla.
The separate coverage/overpopulation thresholds are outside this correction's scope.

The implementation in `ScriptExtenderFixes/Popularity` validates the audited native
and managed game fingerprints before registering. Unknown report implementations
are skipped independently. Mission observers and the GUI publisher survive startup
cleanup; ending a mission closes only the logical gate. Snapshots are read from the
current perspective, including paused checks and ration/tax previews. Public text
setters retain Vanilla labels; signed church/cathedral sums never enter the identity
byte. Overflow leaves the original display intact and produces a throttled error.
One `SE_POPULARITY_DISPLAY` confirmation is logged per corrected session.

The independent `tests/PopularityDisplay.Tests` suite covers all 41 modifiers, engine
boundary callbacks and allocation checks. In the warmed .NET test runtime, effective
value capture and calculation allocate no per-call objects; UI text output still
creates strings. This is not a Unity frame-time or multiplayer performance claim.
The original testmod correction was accepted in-game; the transferred implementation
still needs its own game/editor/save-load and real host/client acceptance.

## UU-ImGUI shutdown

The shutdown fix addresses an intermittent Alt+F4 crash in the UU-ImGUI API managed
DLL and its `cimguiaio.dll` bundled with the Script Extender (audited: UU-ImGUI 1.6.7
in SHCDE-SE 2.14.1). Compatibility is determined by the features the fix uses, not
by file hashes or the version label: the eight methods with their signatures and
IL/native-call contracts, loaded/disk module identity for the metadata it reads,
and a loaded `cimguiaio.dll` identical to the one shipped beside the managed DLL.
Unity Mono needs the MethodBuilder backend for these native call signatures: a
permanent managed compiler hook routes only copies of the eight methods, including
internal original backups, through that backend. Before the first UU-ImGUI hook, a
private probe hook proves that the installed MonoMod uses this routing for edited
bodies and backups and that the generated thiscall `calli` keeps every argument and
the result. Other method generation and process-wide MonoMod settings keep their
existing behavior. Binaries without these contracts are skipped with a
`SE_IMGUI_SHUTDOWN_FIX` log reason; other services remain available. If installation
fails after a hook was already applied, the applied hooks stay in place but inactive
(the original UU-ImGUI behavior), because the render thread may be running them.
Recheck the shutdown semantics after upstream updates.

## Interpolation event reuse

On Extenders that allocate a new `UnitUnityVisualInterpolateEventArgs` before each
`UnitR3EventHooks.OnUnitUnityVisualInterpolate` notification, APIShared avoids that
allocation only for receivers whose handlers provably cannot retain
or forward the arguments. Before the first unknown or retaining receiver actually runs,
the notification is promoted to a fresh object. All subsequent receivers of that notification
receive the same fresh object, preserving callback mutations and allowing it to be retained.
R3 operators and custom observers are treated as unknown. Newly registered receivers are
checked at their actual delivery; short-lived subscriptions cannot bypass this boundary.

The implementation copies the audited R3 delivery loop into a private, non-generic stand-in.
It does not patch `Subject<T>.OnNext`, avoiding effects on other events through Mono's
shared generic code. R3 subscription versions, ordering, disposal and error handling remain
in that loop. No callback runs under an added lock. Nested hook calls and other threads use
fresh arguments. A finally wrapper balances notification state even after an exception;
there is no per-frame recovery callback. Unknown method contracts or existing patches of
the audited dispatch methods decline the optimization and keep SE's original path.

On Script Extender 2.15.0's pooled path, APIShared instead publishes one fresh copy per
notification with active subscribers. Every observer in that notification sees the same
copy. Retaining it preserves the `Chimp` reference and phase across later renders. The
Extender still resets and returns its private instance and invokes its original game
trampoline. This adds one event-argument allocation per delivered notification while the
option is active. With the option off, subscribers must follow the Extender's callback-only
lifetime and copy values that they need to retain.

On 2026-12-02, with the 2.15.0 assemblies on x64 desktop .NET Framework, the compiled
copy method allocated 32 additional bytes per call in three batches of 100,000 calls
after warm-up. The control returned the same input without allocation. This measures
the copy alone. Unity frame time and R3 delivery costs require separate measurement.

## Hunter event unit ids

Two Script Extender Hunter events report the wrong unit (Extender 2.14.3 with RedBird 1.5.0):

- `UnitR3EventHooks.OnUnitHunterQueryTarget` reports every Hunter as unit 2
  (Extender issue 123). Its stack offset assumes a larger register save than RedBird performs,
  so `HunterUnitId` reads a constant of the unit dispatcher.
- `UnitR3EventHooks.OnHunterPickUpMeat` reads `UnitId` from a register the Hunter update sets
  only after the hook, so the value is unrelated to the Hunter.

APIShared subscribes to both events before every consumer and replaces the ids with the
correct Hunter: the querying unit recorded natively at the query's entry, and the unit the
dispatcher is updating during the pickup. Consumers subscribed after APIShared need no change.
If the Extender reports the correct id itself, nothing changes. The correction is bound to the
audited native image and needs the [Hunter native sites](HUNTING.md#implementation); without
them the events keep the Extender's values and APIShared logs `SE_HUNTER_EVENT_IDS`. See the
native contract in [UpdateToNewDLL](../UpdateToNewDLL.md#hunter-native-sites).

## Projectile event IDs

`UnitR3EventHooks.OnUnitTakeProjectileDamageEx` and `OnUnitKilledByProjectile`
report the actual hit unit in `AttackedUnitId` and its projectile slot in
`ProjectileId`. Existing subscribers receive the corrected values. The damage
event keeps its attacker, phase and writable damage. The kill event keeps its
Pre delivery point during death processing. The Extender still determines
which damage and death paths publish events.

The [implementation](../src/ScriptExtenderFixes/ProjectileEvents/ProjectileEventCorrection.cs)
is compiled into the matching [dependency bootstrap](DEPENDENCY_BOOTSTRAP.md).
It selects corrected callbacks before the Extender publishes its native hooks.
Compatibility requires the audited native image and matching managed registration
and callback IL. See [the native update contract](../UpdateToNewDLL.md#script-extender-projectile-event-identity).

Use the same corrected runtime/bootstrap pair and supported game and Extender
builds on every peer when gameplay depends on these IDs. Mixed setups can make
different simulation decisions even when the displayed APIShared version matches.

## Configuration

BepInEx writes the settings to `BepInEx/config/APIShared_Serp.cfg`:

    [ScriptExtenderFixes]
    EnableImGuiShutdownFix = true
    EnableInterpolateEventReuse = true

Both fixes default to enabled and take effect after restarting the game.
The existing interpolate setting remains supported; setting it to false retains the original path.
Neither option is a network setting and no live unpatching occurs.

At the first close, menu exit, or quitting notification, a terminal shutdown gate
stops new ImGui work. Subsequent Present/Resize callbacks call the existing native
trampolines directly. Already admitted callbacks may finish; the fix never frees
their contexts. Window messages continue to the saved original WndProc, and its
stored predecessor cannot be replaced with the ImGui hook itself. Context destruction,
native hook removal, and native DLL unloading are suppressed during shutdown;
the operating system reclaims resources at process exit. The existing managed
`OnDestroyed` notification and context clearing in `ProcessExit` are preserved.
Rendering, input and normal menu callbacks before shutdown retain their behavior.

## Testing

Fixes must be tested with controlled competing callbacks and installed-game checks.
An official upstream correction must be inspected before updating support or
retiring a workaround. Do not install a competing patch for the same owned methods.

`SaveContextTests` compares unchanged official exporter/factory copies with the actual
production transformations. Native Original, owner editor storage and the unrelated
factory tail are controlled; the decoder, setup, handler dispatch and exception paths
remain real. Its startup-readiness control does not install hooks or verify native save
success, final deployed hook coexistence, file replacement or live-game save/load.
