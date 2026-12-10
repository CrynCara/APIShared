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
  Cleared, then Restored for each mark.

## Player placement

`TrySetLocalPlacement(variant)` starts a placement mode for the local player, `ClearLocalPlacement`
ends it. The mod's control starts the ordinary Vanilla placement of the native building next to it.
Each placement click is bound to the variant, its tile and the player. When the native build whose
final arguments cover that tile runs and creates one building of the variant's type for this player,
that building is marked: in the same simulation step in single player, through `RequestMark` in real
multiplayer. A rejected placement marks nothing. Ending the mode right after a click does not lose
the click. Cost, availability and placement rules stay with Vanilla and the existing brokers.

In multiplayer the mark arrives some ticks after the building. A variant that must not behave like
its template meanwhile needs its own rule for that interval.

## AI castle plans

A planner assigns variants to the steps of the imported castle plans:

    BuildingVariants.TryRegisterPlanner(MyGuid, "castles", plan =>
    {
        for (int step = 1; step <= plan.StepCount; step++)
            if (plan.GetMapper(step) == MyPlanNumber)
                plan.TryAssign(step, bazaar, eMappers.MAPPER_INN, out _);
    }, out reason);

It runs before every native mission start for each plan of each AI player. How the mod recognizes its
steps is its own business: an unused mapper number in its castle file, or a step index of a castle it
ships. If the plan holds a number the game does not build, the game works with the assigned native
mapper instead. No mapper number is reserved per variant, and no mod needs to patch the native
mapper, size or cost tables.

After a native build step with assignments, each assignment looks for exactly one building which this
step created, of the variant's type, of this player, with its first tile on the planned tile. For a
further building of a compound step, such as a parade ground beside the stone barracks, pass
`anywhere: true`: its side depends on the castle's rotation. Nothing or several matches leave that
assignment unmarked; other assignments of the step are unaffected. A step the AI builds again after a
loss marks again. The resolved assignments are saved with the game.

Buildings the AI places outside its castle plan, such as farms, are not covered; a mod can mark those
from its own simulation code.

## Saving

APIShared owns one [versioned record](SAVE_DATA.md) `APIShared.BuildingVariants` (version 1,
gameplay saves, simulation-relevant). Entry `marks` holds, ascending by building ID, the building's
ID, GlobalId, native type, value and variant key; entry `plans` holds the castle plan assignments.
Equal state gives equal bytes on every peer.

- A load restores a mark only if its building still has the saved GlobalId and type.
- Marks of a mod that is not installed stay dormant: they are not shown to anyone, still hold their
  building, and are saved again. They return when the mod is registered before a later load.
- A damaged record is logged and ignored as a whole.

## Multiplayer

Register the same variants and planners on all peers, normally guarded by a
[simulation agreement](API_CATALOG.md#multiplayer-simulation-agreement) through `IsEnabled`. Marks change in simulation order, which
is identical everywhere. Records are compared before a multiplayer save loads, and the marks take
part in [host-authoritative repair](THIRD_PARTY_GUIDE.md#host-authoritative-mod-data-during-repair).
There is no per-tick divergence check.

## Limits

- At most 8192 marked buildings, building IDs up to 65535.
- Marks are not stored in map files from the editor.
- Wall, moat and pitch steps of a castle plan place no building and cannot be assigned.
- Not yet tested with two players; see [TODOMPTests](../TODOMPTests.md).

## Implementation

`BuildingVariantLedger` holds marks and plan assignments without any game access except one injected
identity reader, so `BuildingVariantTests` run the production code. Views are copied on change.

Nothing runs per tick or frame, and the building table is never scanned. The registry subscribes to
the Extender's building spawn event at the first registration; the removal and build observations of
[world mutations](WORLD_MUTATIONS.md) are enabled only while marks or pending clicks exist; the owner
of the AIV build-step hook asks for each step whether it has assignments, which costs one read in a
mission without any. The one managed hook, on `EngineInterface.PlaceMapperItem`, is installed by the first
placement mode.

Castle plans need no native hook. Between `BeforeNativeStart` and `AfterNativeStart` the registry
writes the native mapper into the assigned steps of the imported plan data, which the game decodes
during the start, and then puts the original numbers back. From then on the game's own plan state
holds an ordinary building. The audited layout is in
[UpdateToNewDLL](../UpdateToNewDLL.md#ai-castle-plan-variants).
