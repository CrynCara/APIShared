# Player unit orders

`APIShared.Units.UnitOrders` gives a player's units the orders a human player gives with
a mouse click: move to a tile, place ladders on an enemy wall, attack a wall, a unit or a
building. It calls the game's own command executors, so the result is the same native
group and the same native order a click creates.

## How a click becomes an order

The game turns a click into Chores (queued commands that every peer executes in the same
tick). Each Chore handler only unpacks its fields and calls one executor with the Chore's
source player:

| Chore | Executor (RVA) | What it does |
|---|---|---|
| 15, mode 0 | `0x19A5D0` | Clears the player's command-group marker (unit +0x70A) on all of the player's units |
| 16 | `0x191250` | Forms a new tribe from the units whose bit is set in the selection bitfield (unit manager +0x74) |
| 17 | `0x196100` | Group move: tribe move order `0x11B520` |
| 36 | `0x199C70` | Targeted group order: tribe order `0x11E960` (command, arg1, arg2, arg3) |

The tribe ID comes from `0x11D1B0`, which reserves a free tribe slot when the selection is
queued. `UnitOrders` runs reservation, Chore 15, Chore 16 and the order executor directly,
in this order, with the bitfield written from your unit list.

The click handler (`0x8C5F0`) picks the command from the cursor action:

| Click on | Command | Arguments |
|---|---|---|
| Ground | Chore 17 move | x, y, patrol 0, flags 1 (0x81 with the troop-mode toggle) |
| Enemy wall/crenel, laddermen selected | 24 AttachLadderToWall | tile ID of the cursor tile |
| Enemy wall, attackers selected | 23 AttackWallTileId | tile ID of the cursor tile |
| Enemy unit | 4 AttackUnit | unit ID, unit global ID |
| Enemy building | 9 AttackBuilding | building ID, building global ID |

The tile ID is `rowStart[y] + x` (`GameTileManagerAPI.GetTileId`).

## API

```csharp
bool UnitOrders.TryMove(int playerId, IReadOnlyList<int> unitIds, int x, int y, out UnitOrderReceipt receipt, out string reason);
bool UnitOrders.TryAttachLadders(int playerId, IReadOnlyList<int> unitIds, int x, int y, out UnitOrderReceipt receipt, out string reason);
bool UnitOrders.TryAttackWall(int playerId, IReadOnlyList<int> unitIds, int x, int y, out UnitOrderReceipt receipt, out string reason);
bool UnitOrders.TryAttackUnit(int playerId, IReadOnlyList<int> unitIds, int targetUnitId, out UnitOrderReceipt receipt, out string reason);
bool UnitOrders.TryAttackBuilding(int playerId, IReadOnlyList<int> unitIds, int buildingId, out UnitOrderReceipt receipt, out string reason);
bool UnitOrders.IsAvailable { get; }
```

`UnitOrderReceipt` reports the native tribe (`GroupId`), how many requested units joined it
(`GroupedUnits`), the executor's return value (`NativeResult`) and, for ladders, how many
laddermen received a wall position (`LadderTargets`).

### Rules

- **Lock.** Call while your thread holds the engine monitor (`EngineInterface.threadLock`),
  between simulation ticks; `AutomationRun.InSimulation` does this. Without the monitor
  every method returns false. Orders take effect from the next tick.
- **Modes.** Single player and local skirmish only (native Chore network state 0 or 99; a
  local skirmish runs with the multiplayer-type state 99). Real multiplayer, the map editor
  and every other network state are refused, because a direct call would bypass the Chores
  that keep peers in sync.
- **Units.** A unit is accepted when its ID is in range, it exists and is alive (native
  state 2 and no death marker), it belongs to `playerId` and it is free (native +0x8F8 is
  zero, the same check the Chore 16 executor makes). Other IDs and duplicates are skipped;
  the call fails only if no unit remains. Any player 1 to 8 can be ordered, but an AI
  controller may give its own units new orders right away.
- **Group.** Like a new click selection, each call clears the player's command-group
  marker on all of the player's units and forms a fresh group. Earlier groups keep their
  current orders. The local player's on-screen selection is not changed; the next human
  selection forms its own group. A failure after forming (for example a move without a
  route) leaves the units grouped without a new order.
- **Results.**
  - `TryMove` returns false when the native move finds no route (`NativeResult` 0). A wall
    top is reachable only over stairs, a gatehouse or a placed ladder.
  - `TryAttachLadders` needs at least one ladderman (type 29) and returns false when the
    native search found no enemy wall position (`LadderTargets` 0). The search starts at
    the given tile, spreads up to ten steps over ground the group leader can reach and
    pairs ground tiles with adjacent walls not owned by the player. Give the enemy wall
    tile or a ground tile in front of it. Other unit types in the group get no order.
  - `TryAttackWall` and `TryAttackBuilding` return true once the order is issued; unit
    types that cannot attack the target ignore it, as after a click.
  - `TryAttackUnit` returns false when the native order rejects a stale target identity.
- Methods do not throw for game-state reasons. Native exceptions are not caught.

## Example: ladders, then archers onto the wall

```csharp
string reason = null;
bool ok = run.InSimulation(mission, () =>
    UnitOrders.TryAttachLadders(player, laddermen, wallX, wallY, out var receipt, out reason));
// Wait until ladders stand (for example poll the wall tiles or wait some hundred ticks).
run.InSimulation(mission, () =>
    UnitOrders.TryMove(player, archers, wallX, wallY, out var receipt, out reason));
```

Log the receipt: `group 1234, units 5, native 1, ladder walls 5` means five laddermen were
sent to five wall positions.

## Implementation

[UnitOrderNative.cs](../src/Units/Orders/UnitOrderNative.cs) validates the five executor
bodies by SHA-256 against the load image of the supported `CrusaderDE.dll`, registers their
entries as `CallOnly` under `Units.PlayerOrders` and calls them through the live entries.
Detours by other mods on these entries run as for every native caller. The Script Extender
detours of the tribe orders `0x11B520` and `0x11E960` run as well.
[UnitOrderTests.cs](../tests/APISharedTests/UnitOrderTests.cs) checks the bodies, that the
Chore 15/16/17/36 handlers call exactly these executors, the ladder click path (command 24
with the cursor tile ID) and the unit admission.

## Not included

Attack-ground for ranged units (command 5), digging moats (6/7), siege-engine manning,
patrol paths and the multiplayer Chore path are not exposed.
