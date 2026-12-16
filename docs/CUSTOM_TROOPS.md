# Own troops and own barracks

This guide puts the pieces together for a mod that adds **its own troop types and the building that recruits them**, for the
human player and for AI lords. Each piece has its own reference: [unit identities](UNIT_IDENTITIES.md),
[building variants](BUILDING_VARIANTS.md), [lord graphic variants](LORD_GRAPHIC_VARIANTS.md) and [audio](AUDIO.md).

## The model: a variant on a native carrier

The game has a fixed list of unit types (`eChimps`, 0..88). Their behaviour comes from per-type function tables inside the game:
whether a unit shoots while walking, digs, climbs ladders, rides or fights in melee. A new type number cannot be added. A spawned
type 89 crashes the game on its first behaviour call.

A troop of your own is therefore a **variant**: an APIShared mark on a unit of a native **carrier** type. The carrier decides the
behaviour. The variant decides:

- who the unit is (saved, shown and counted as your troop),
- its graphics and voice,
- its own values (the "type row", below),
- where and for what price the AI recruits it.

Choose the carrier by behaviour:

- A horse archer variant needs a horse archer carrier if it is to shoot while riding.
- A digging infantry variant needs a European carrier that digs.

Values that are not listed below stay the carrier's.

## Step 1: the building

Register a building variant on a native building type. Example: a barracks of your own on the stone barracks.

    var reg = new BuildingVariantRegistration(MyGuid, "my-barracks", eStructs.STRUCT_BARRACKS_STONE)
    { IsEnabled = () => !GameModeHelper.IsRealMultiplayer() };
    BuildingVariants.TryRegister(reg, out BuildingVariant barracks, out string reason);

- **Human player.** A build button of your own starts `BuildingVariants.TrySetLocalPlacement(barracks)`. The next building the
  player places becomes your barracks. Your mod draws it differently ([paint](PAINT.md)) and gives it its own panel
  ([building panels](BUILDING_PANELS.md)).
- **AI.** Name the variant in the AI lord file (step 4). Without code, the `nth` castle plan step that builds the native type
  becomes your building.

## Step 2: the troop

Register the troop on its carrier and give it its values once at startup. Use the Unity thread, after APIShared is ready:

    if (api.UnitIdentities.TryRegisterVariant("shieldbearer", (int)eChimps.CHIMP_TYPE_PIKEMAN, out var troop, out string why))
        troop.TrySetValues(new UnitVariantValues
        {
            ArrowDamageTaken = 300, SlingDamageTaken = 300, JavelinDamageTaken = 500,
            Speed = 3,
            RecruitBuilding = MyGuid + ":my-barracks",
            RecruitGold = 50,
            RecruitGoods = new[] { new UnitVariantGoodsCost(eGoods.STORED_SPEARS, 1), new UnitVariantGoodsCost(eGoods.STORED_LEATHER_ARMOUR, 1) },
        }, out why);

The full key of the troop is `<owner GUID>:<variant id>`, here `MyGuid:shieldbearer`.

The human player's recruitment is your mod's: your barracks panel takes the price and marks the new unit with
`troop.TryMark(unitId, globalId, out reason)` from simulation code. APIShared handles the AI recruitment (step 4).

## Step 3: the type row (`UnitVariantValues`)

Every value is optional. Null keeps the carrier's value. Values apply to every unit marked as the variant, on every peer.

| Value | What it changes |
|---|---|
| `ArrowDamageTaken`, `BoltDamageTaken`, `SlingDamageTaken`, `JavelinDamageTaken` | Damage of one hit of that projectile, in the game's own units (arrow against a knight 150, a heavy camel 250, a pikeman 1000). The game's final damage is scaled by variant/carrier, so all other modifiers still apply. |
| `Speed` | Walking speed step as in the game's table: lower is faster (archer 1, heavy camel 2, slowest 6). Applied as a difference to the carrier's step, so terrain and running still add. |
| `AttackRange` | Ranged reach in tiles: archer 54, slinger 22. The arrows' flight speed is adjusted, so arrows still land. On screen a range R reaches about R × 1.41 tiles along a screen line. |
| `PathfindingAs` | Native type whose pathfinding rules the variant uses: ladders, walls, large-unit rules. For example, a camel variant with the spearman's rules may climb ladders and walk on walls. |
| `RecruitBuilding` | Building variant (`<guid>:<id>`) where **AI** players recruit it. Without it, the AI recruits in the carrier's building. |
| `RecruitGold`, `RecruitGoods` | Price an **AI** player pays instead of the carrier's. An empty goods list makes it free of goods. |
| `RecruitCharge` | An extra **AI** cost for things that are not native goods, for example another mod's armour. Reserve the stock before recruitment and return a reservation with commit and release callbacks. A null reservation refuses the recruit. |
| `VoiceBank` | Voice for selection and orders: a native bank (for example `"assassin"`) or one of your own from `UnitVoiceBanks`. |

## Step 4: AI lord files

Two extra fields in a `.lordjson` (custom or extended lords) are enough. The game ignores what it does not know. APIShared
translates the names before the game reads the file.

    "building_variants": [
        { "variant": "mymod:my-barracks", "replaces": "STRUCT_BARRACKS_STONE", "nth": 1 }
    ],
    "defensive_troops": [ "shieldbearer", 70, "mymod:shieldbearer", "mamluk", 81, 0, 0, 0 ],
    "harrasment_troops": [ "mamluk", 78, 0, 0, 0, 0, 0, 0 ]

- **Which fields.** Every troop field of a lord file can name a variant, and each entry is used exactly where the game
  reads it:
  - `defensive_troops`, `harrasment_troops` (8 entries each),
  - `siege_wall_troops` (24 entries),
  - `siege_moat_troop`, `siege_herring_troop`, `siege_storm_troop`, `siege_cover_troop`, `siege_shock_troop`,
    `siege_reserve_troop`,
  - `moat_digger_type`, `bodyguard_type`, `economy_protection_type`.
- **Troop names.** A troop entry may be:
  - a number,
  - a game type name (`ARCHER` or `CHIMP_TYPE_ARCHER`),
  - a variant key (`mymod:shieldbearer`),
  - a variant's bare name, when only one mod uses it.

  APIShared rewrites names to carrier numbers, so the game reads a valid file.
- **What the AI then does,** in skirmish and single-player custom games:
  1. **It builds your barracks.** The `nth` step of each castle plan that builds the `replaces` type is marked as your building.
  2. **It recruits the variant only while it owns that building.** Without one, the entry is recruited as the plain carrier.
  3. **The recruit goes to your building and the AI pays your price.**
     - Gold-only carriers (mercenary, Arabian, Bedouin types) walk to the building.
     - European carriers (archer to knight) walk to their own parade tile around it. Each unit gets its own tile, ring by
       ring, also for buildings without an entrance.
     - Explicit variant gold and materials replace the carrier quote. Omitted values use the live carrier quote. The game still handles horses separately. The owner reservation commits with the confirmed variant.
     - This works even when the AI has none of the carrier's own buildings: a camel variant needs no Bedouin palisade.
- **Recruits outside these fields.** AI recruits of the carrier from other sources (for example engineers) become the variant
  in the same share as the lord file's entries.

## Graphics and voice

- **Graphics.** A lord graphic package with `"unitVariant": "<guid>:<id>"` in its `package.json` (or
  `LordVariantPackage.WithUnitVariant`) is drawn only for units marked as that variant.
- **Voice.** `VoiceBank` gives the variant its own voice.

## Pitfalls (found in game tests)

- **One stone barracks per AI castle.** The AI keeps only one stone barracks. A castle plan with two stone barracks rebuilds
  them in turn, and the mark moves each time. Use `"nth": 1` and castles with one barracks.
- **The AI sells goods.** A lord's `sell_all` list sells weapons and armour that the variant needs. The variant is then
  refused ("cannot pay … refused" in the log). Keep the variant's goods out of `sell_all`.
- **European carriers keep their horse requirement.** For a variant with explicit `RecruitGoods`, the recruitment
  executor checks and charges the variant materials. The carrier's separate horse requirement still applies.
- **Moat diggers need a military building.** The game sends moat diggers only while the AI owns a barracks, mercenary post
  or Bedouin palisade (of any kind). With one of them, a digger variant is recruited in its own building.
- **Not covered:**
  - campaign and missions,
  - real multiplayer.
- **Marks and the transformation.** A recruit is marked while it is still a peasant walking to the building. It keeps the mark
  while the game turns it into the carrier.

## Checking it in game

APIShared logs every lord-file translation, every castle plan assignment and every AI recruit decision:

- "marked as …, walks to building …, paid …"
- "cannot pay …"
- "no living …, recruited as carrier …"
- "no living … and no native building of carrier …; refused"

Every decision names its source, for example `defensive_troops[2]`, `siege_storm_troop`, `siege_wall_troops[5]`,
`moat_digger_type`, `bodyguard_type` or `share of carrier 83`.

Counters for test plugins (static fields, read by reflection) are in:

- `UnitVariantRecruitment`,
- `UnitVariantRecruitSpawnNative` (parade tiles),
- `UnitVariantBuildingAdmission`,
- `UnitVariantLordFiles`,
- `UnitIdentityRegistry` (reconcile removals).

## Example

xCara's Sultan's Barracks uses every part of this guide:

- A stone barracks variant with its own build button, panel and graphics.
- Three troops on three carriers:
  - Mamluk on the heavy camel: arrow damage 200, sling 120, faster.
  - Qaraghulam on the knight.
  - Shield Bearer on the pikeman: arrow 300, javelin 500, slower.
- Lamellar armour as a `RecruitCharge` returning a `UnitVariantRecruitReservation`.
- AI lords that build the barracks and recruit the troops from their lord files.
