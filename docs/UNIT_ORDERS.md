# Player unit orders

`APIShared.Units.UnitOrders` submits an immediate order for a group of live
units in single player or local skirmish. Use `TryMove`, `TryAttachLadders`,
`TryAttackWall`, `TryAttackUnit` or `TryAttackBuilding` under the current engine
monitor. Tile coordinates use the Script Extender map convention. The game
forms a fresh command group and applies native unit eligibility.

## Composition with command mods

Programmatic orders use the shared group command publishers. A mod can detect
the explicit local origin with `UnitOrders.IsProgrammaticOrder(groupId)`
synchronously during dispatch. A programmatic destination carries no UI
gesture, formation shape or Shift modifier. Path and eligibility rules for
the resulting command still apply.

Requested units are checked before grouping. The native selection executor
uses a temporary selection bitfield whose original bytes are restored before
dispatch. Native grouping updates command-group markers and membership. A
subsequently refused command can therefore still report a newly formed group.
Use the group slot only in the current world and verify its current identity
before retaining it for delayed work.

## Receipts

The `Disposition` distinguishes a refused command, a native acknowledgment,
a participant-handled command and a dispatch whose result was unconfirmed.
Treat an unconfirmed dispatch as potentially effective before retrying.
`NativeResult` carries the observed original return when available. It
measures dispatch, while arrival or attack contact requires later observation.

`LadderTargets` reports observed fresh wall assignments on the grouped
laddermen. Assignment and actual ladder installation are separate events.
The receipt counts changed assignments and leaves an unobserved result
unspecified. Wait for a live installed ladder before requesting ascent.

[BepInEx setup and availability](THIRD_PARTY_GUIDE.md)

## Native validation

The current audited Chore executors reserve, clear and form the group, then
dispatch through the live group move or targeted entry. The stock move
executor returns the group mover's result. The shared move detour preserves
that value while retaining the existing public continuation contract. The
group publisher observes originals before mutable Post notifications. See
[the native update guide](../UpdateToNewDLL.md).