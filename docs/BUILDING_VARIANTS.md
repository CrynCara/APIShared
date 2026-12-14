# Building variants

`APIShared.Buildings.Variants.BuildingVariants` is the shared registry of building variants. A
variant is a mod's own kind of a native building: the game sees an ordinary inn, the mod makes it a
bazaar. The registry answers which live buildings carry which variant, saves that, binds a player's
placement and an AI castle plan step to a variant, and tells mods about changes. Buttons, art, texts
and gameplay rules stay with the mod.

Contracts are documented at the declarations in
[BuildingVariantContracts.cs](../src/Buildings/Variants/BuildingVariantContracts.cs),
[BuildingVariants.cs](../src/Buildings/Variants/BuildingVariants.cs) and
[BuildingVariants.Runtime.cs](../src/Buildings/Variants/BuildingVariants.Runtime.cs). The compiled
[BuildingVariantExample](../examples/ThirdPartyMod/BuildingVariantExample.cs) shows a complete
consumer, including the step from a mod's own mapper number in a castle plan to the registry.

## Usage

Register once at startup on the initialized Unity thread after APIShared readiness, before the first
mission and identically on every peer:

    var registration = new BuildingVariantRegistration(MyGuid, "bazaar", eStructs.STRUCT_INN)
    { IsEnabled = () => featureAgreedByAllPeers };
    if (!BuildingVariants.TryRegister(registration, out BuildingVariant bazaar, out string reason)) Log(reason);
    BuildingVariants.TryRegisterObserver(MyGuid, "bazaar", OnChange, out reason);

When a registration is refused, leave the building Vanilla.

- **Identity.** Owner GUID and variant ID name a variant everywhere: in saves, in requests and in
  diagnostics. Native enums, mapper numbers and registration order play no part. Any number of
  variants, of one or several mods, may use the same native type.
- **One variant per building.** A mark belongs to one building ID with its GlobalId and native type.
  A second variant gets `Conflict`: the existing valid mark is kept and the conflict is reported
  once. Other data a mod keeps about the building, for example in [building state](BUILDING_STATE.md),
  is independent and may coexist.
- **End of a mark.** A mark ends when its building is removed or another building takes its ID, when
  its owner unmarks it, and at mission boundaries. Nothing is transferred to a replacement building;
  a mod that implements a transformation marks the new building itself. A captured building keeps
  its mark.
- **Simulation.** `TryMark`, `TryUnmark` and `TrySetValue` work only from deterministic simulation
  code that runs identically on every peer. `RequestMark` sends an authenticated Chore from Unity;
  every peer checks that the sender owns the living building.
- **Value.** Each mark has one saved 32-bit value for its owner, for example a loadout index or
  flags. Larger data belongs in the mod's own record.
- **Reading.** `BuildingVariants.Current` is an immutable view of the marked buildings. Any thread
  may keep and read it; a lookup is two array reads. `IsMarked(variant, id, globalId)` suits paint
  callbacks and [panel selectors](BUILDING_PANELS.md):

      Selects = context => BuildingVariants.IsMarked(garrison, context.BuildingId, context.GlobalId)

- **Changes.** Observers receive Marked, Restored, ValueChanged, Ended and Cleared. A load sends
  Cleared, then Restored for each mark. Each change reaches every observer before any change which
  an observer causes from its callback: if the first observer sets the saved value on Marked, a later
  observer receives Marked and then ValueChanged, never the other way round.
- **Predicates and callbacks.** `IsEnabled`, `Accepts`, observers and planners run without any lock
  of the registry, so they may use the mod's own locks. Before a mark is committed, the registry
  checks again that the same building lives on the ID and that no other mark has claimed it.

## Player placement

`TrySetLocalPlacement(variant)` starts a placement mode for the local player, `ClearLocalPlacement`
ends it. The mod's control starts the ordinary Vanilla placement of the native building next to it.

A click counts only when the game accepts it. The click handler runs inside the engine monitor, and
the registry binds the click to the one build order (Chore 28) which the handler queued for this
player, by its native command ID. A click the game refuses, for example for missing goods, queues no
order and leaves nothing behind, so a later ordinary build on the same tile stays ordinary. When the
bound order executes and its build covers the clicked tile and creates one building of the variant's
type for this player, that building is marked: in the same simulation step in single player, through
`RequestMark` in real multiplayer. An accepted order keeps its variant for as long as Vanilla keeps it
pending: when the mode ends before the order runs, through a pause or skipped multiplayer frames, and
however many orders wait. The binding remembers the order's Chore slot, sender and command ID; it is
reclaimed once that slot no longer holds the same pending order (carried out, refused at execution, or
the slot reused), checked on the next click or order execution, and the mission reset clears the rest. In the map editor the handler builds at once; the building belongs to the editor's active
player, and the [map file](#saving) keeps its mark. Cost, availability and placement rules stay with
Vanilla and the existing brokers.

The placement helper covers commands that create one building of the variant's type. A stockpile
placement creates four goods yards and therefore stays unmarked; a mod can mark one of them from its
own simulation code.

In multiplayer the mark arrives some ticks after the building. A variant that must not behave like
its template meanwhile needs its own rule for that interval.

## AI castle plans

A planner assigns variants to the steps of the imported castle plans:

    BuildingVariants.TryRegisterPlanner(MyGuid, "castles", plan =>
    {
        if (!featureAgreedByAllPeers || !MyCastles.Contains(plan.Fingerprint)) return;
        for (int step = 1; step <= plan.StepCount; step++)
            if (plan.GetMapper(step) == MyPlanNumber)
                plan.TryAssign(step, bazaar, eMappers.MAPPER_INN, out _);
    }, out reason);

It runs before every native mission start for each plan of each AI player, the plans of every
installed castle set included. If the plan holds a number the game does not build, the game works
with the assigned native mapper instead. No mapper number is reserved per variant, and no mod needs to
patch the native mapper, size or cost tables.

- **Own plans.** Another mod may use the same placeholder number in its castles. `plan.Fingerprint`
  is the SHA-256 of the plan exactly as the game imported it, before any assignment: equal on every
  peer and in every session for the same castle file, different for castles that differ in any step,
  tile or pause. A mod lists the fingerprints of its own castle files and assigns only to those. To
  read them, let the planner log `Fingerprint` for a plan that contains its placeholder but is not
  listed, start a skirmish with the castle as an AI, and copy the value; renew it when the castle
  file changes. The [example](../examples/ThirdPartyMod/BuildingVariantExample.cs) does this.
- **Switching the feature off.** `IsEnabled` only stops new marks. A planner keeps translating its
  placeholder into an ordinary building unless it applies the same agreement or feature switch
  itself, as in the example above.
- **Failures.** A planner that throws loses its assignments to that plan; those of other planners
  are kept.

After a native build step with assignments, each assignment looks for exactly one building which this
step created, of the variant's type, of this player, at the assignment's `BuildingVariantPlanAnchor`:

- `StepTile` (the default): the building starts on the step's tile, the first tile of its main building.
- `Offset(x, y)`: the building starts that many tiles away. A stockpile step creates four goods yards
  at fixed offsets from its tile, so two variants can each take one yard:

      plan.TryAssign(step, northYard, eMappers.MAPPER_STORES, BuildingVariantPlanAnchor.Offset(3, 0), out _);
      plan.TryAssign(step, southYard, eMappers.MAPPER_STORES, BuildingVariantPlanAnchor.Offset(0, 3), out _);

- `Anywhere`: the step's only building of that type, wherever the game puts it. Use it for a parade
  ground beside a barracks or guild, whose side depends on the castle's rotation. It stands alone for
  its type in a step; where the step creates several buildings of the type, it stays unmarked.

Assignments of one type in a step need different exact anchors. Nothing or several matches leave that
assignment unmarked; other assignments of the step are unaffected. A step the AI builds again after a
loss marks again, also when only one of its buildings is rebuilt. The resolved assignments and their
anchors are saved with the game.

Buildings the AI places outside its castle plan, such as farms, are not covered, and neither is the
initial keep, which the start builds outside any observed build step. A mod can mark those from its
own simulation code.

### Building variants in AI lord files

Without code, an AI lord file (`.lordjson` in the custom or extended lord folders) can name building
variants for that lord's castles. The game ignores the extra field; it may sit at the top level or
inside `"lord"`:

    "building_variants": [
      { "variant": "xcara.sultansbarracks:sultans-barracks", "replaces": "STRUCT_BARRACKS_STONE", "nth": 2 }
    ]

In every castle plan of that lord, the `nth` step (default 1, counted in plan order) which builds the
native structure `replaces` gets the variant, with the step's own mapper, so cost, size and placement
stay Vanilla. `replaces` is an `eStructs` or `eMappers` name, with or without its prefix, or an
`eStructs` number, and must be the variant's building type. A castle with fewer such steps keeps them
all ordinary; for example `"nth": 2` leaves a castle with one stone barracks unchanged and keeps the
first one ordinary in a castle with two. APIShared's own planner reads the lord of each AI player from
the skirmish setup, so this applies to skirmish and single-player custom games only, never to real
multiplayer, the campaign, missions or the map editor. The variant must be registered and enabled; the
log names every assignment and every entry that could not be used.

An AI keeps only one stone barracks: in a castle plan with two, it rebuilds the two steps in turn and the
mark moves with each new building. For the stone barracks use `"nth": 1` in castles with one. Troops
recruited in such a building: [own troops and barracks](CUSTOM_TROOPS.md).

## Saving

APIShared owns one [versioned record](SAVE_DATA.md) `APIShared.BuildingVariants` (version 1,
scope `SaveGamesAndMaps`, simulation-relevant). Entry `marks` holds the distinct variant keys once,
then, ascending by building ID, the building's ID, GlobalId, native type, value and key index; entry
`plans` holds the castle plan assignments in the same way. Equal state gives equal bytes on every peer.

- **Maps.** A map saved in the editor keeps its marks. Reopening it in the editor restores them;
  playing it adds them to the marks of the new mission, after the AI castles of its start. A building
  which the start has already marked keeps that mark, and plans are never taken from a map.
- **Limits.** At most 8192 marks and 8192 castle plan assignments, each with at most 1024 different
  variant keys. With keys of the full 128 characters a worst-case entry stays below the 1 MiB entry
  limit, so every state the registry accepts can be saved. A mark beyond a limit is `Refused`; a plan
  assignment beyond it stays unmarked and is reported.

- A load restores a mark only if its building still has the saved GlobalId and type.
- Marks of a mod that is not installed stay dormant: they are not shown to anyone, still hold their
  building, and are saved again. They return when the mod is registered before a later load.
- A damaged record is logged and ignored as a whole.

## Multiplayer

Register the same variants and planners on all peers, normally guarded by a
[simulation agreement](API_CATALOG.md#multiplayer-simulation-agreement) through `IsEnabled`. Marks change in simulation order, which
is identical everywhere. Records are compared before a multiplayer save loads, and the marks take
part in [host-authoritative repair](THIRD_PARTY_GUIDE.md#host-authoritative-mod-data-during-repair)
with a declared bound of 1,843,220 bytes, the largest record including its framing.
`BuildingVariants.IsRepairCovered` is false when the shared repair capacity was already taken by
other mods; marks then stay as each peer has them after a repair, so a mod whose gameplay depends on
equal marks should keep its variants inactive in multiplayer in that case. There is no per-tick
divergence check.

## Limits

- At most 8192 marked buildings with 1024 different variants, building IDs up to 65535.
- Anchor offsets range from -64 to 64 tiles.
- Wall, moat and pitch steps of a castle plan place no building and cannot be assigned.
- The placement helper leaves stockpiles unmarked (four goods yards per command); castle plans and the
  initial keep are described above.
- Not yet tested with two players; see [TODOMPTests](../TODOMPTests.md).

## Implementation

`BuildingVariantLedger` holds marks and plan assignments without any game access except one injected
identity reader, so `BuildingVariantTests` run the production code. Views are copied on change.

Nothing runs per tick or frame, and the building table is never scanned. The registry subscribes to
the Extender's building spawn event at the first registration; the removal and build observations of
[world mutations](WORLD_MUTATIONS.md) are enabled only while marks or pending clicks exist; the owner
of the AIV build-step hook asks for each step whether it has assignments, which costs one read in a
mission without any. The one managed hook, on `EngineInterface.PlaceMapperItem`, is installed by the first
placement mode. While a mode is active it reads the native command counter before and after the click
handler and, if it moved, scans the 500 Chore slots once for the new build order. A binding is checked
against its own slot only when a later click or build order runs, never by polling, so there is at most
one per slot; the executing order is read from the [native Chore context](../UpdateToNewDLL.md#building-variant-placement-orders).

Castle plans need no native hook. Between `BeforeNativeStart` and `AfterNativeStart` the registry
writes the native mapper into the assigned steps of the imported plan data, which the game decodes
during the start, and then puts the original numbers back. From then on the game's own plan state
holds an ordinary building. The audited layout is in
[UpdateToNewDLL](../UpdateToNewDLL.md#ai-castle-plan-variants).
