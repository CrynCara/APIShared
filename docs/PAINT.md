# Shared paint sites

`APIShared.Presentation.PaintEvents` lets several mods change how units, tiles and map
objects are drawn through one APIShared hook per game draw method, instead of each mod
installing its own hook on the same method. Registrations run after the game has drawn,
in a documented order, and use a claim protocol so that two mods replacing the same sprite
do not silently overwrite each other.

Contracts are documented at the declarations in
[PaintEvents.cs](../src/Presentation/Paint/PaintEvents.cs) and
[PaintContracts.cs](../src/Presentation/Paint/PaintContracts.cs). The compiled
[PaintExample](../examples/ThirdPartyMod/PaintExample.cs) shows a registration with a diagnostic.
For per-lord graphic packages built on these sites, see [Lord graphic variants](LORD_GRAPHIC_VARIANTS.md).

## Usage

Register once during plugin startup with your plugin GUID and a stable registration ID.
The first successful registration for a site installs its hook; until then the game method
runs with no APIShared code. Registrations last for the process: return early from the
callback while your feature is off.

```csharp
if (!PaintEvents.TryRegisterBodySprite(MyPlugin.Guid, "unit-art", AfterPaint,
        out string reason, order: -100, files: new[] { myCarrierFile }))
    LogPaintUnavailable(reason);

static void AfterPaint(ref BodySpritePaint paint)
{
    if (!MyBindings.TryGetArt(paint.Renderer, paint.Image, out Sprite sprite)) return;
    if (!paint.TryClaim()) return;        // a lower order already replaced this paint
    paint.Renderer.sprite = sprite;
}
```

The callback receives the paint by reference. Use its methods to claim or change the result
during the call. Assigning the entire value or retaining it is outside the callback contract.
It runs on the painting thread after the game's method and every hook installed beneath the
broker, outside any lock.

### Sites

| Site | Game method | When your callback runs | What you may change | File filter |
|---|---|---|---|---|
| `BodySprite` | `SpriteMapping.SetBodySprite` | After the renderer's sprite, shared material and colour were set, including Script Extender's custom-material hook | The renderer's sprite and material (claim first), colour or other renderer state | Yes |
| `TileGraphic` | `SpriteMapping.setGenericBuildingTileGraphic` | After the tile's image was chosen | `Tile.tileImage` (claim first and preserve construction references when changing visible art) | Yes |
| `Chevron` | `SpriteMapping.getChevronImage` | After the chevron sprite was looked up | The returned sprite, through `TryReplace` | Yes |
| `TileColour` | `gameTile.setTileColour` | After the cell colour was written to the tile's tilemap, including Script Extender's visualizers | The cell colour on `Tile.tilemapRef`; claim it for exclusive use | No |
| `PixieLayer`, `FlyLayer`, `OrgLayer`, `BuildingAnimLayer` | `GameMap.addUpdatePixie`, `addUpdateFly`, `addUpdateOrg`, `addUpdateBuildingAnim` | After the draw-list entry was added or updated, outside the update's scope | The entry's renderer (claim first) | Yes. For `BuildingAnimLayer`, `X`/`Y` are the tilemap coordinates of the current view rotation (as `processTestMap` passes them), and `TileX`/`TileY` carry the draw record's source-map offsets (`sourceMap[8]`, `-sourceMap[9]`), not tiles |
| `WallFillinLayer` | `GameMap.addUpdateWallFillin` | After the wall fill-in entry was added or updated, outside the update's scope | The entry's renderer (claim first) | Fixed to file 54 (anim_castle): the game draws it with `SetBodySprite(renderer, 54, image, ...)` and the method has no file parameter. `LayerPaint` reports `File` 54, `Image`, `Height` and `ObjectId`; `X`/`Y` are the tilemap coordinates of the current view rotation, not game tiles (derive the game tile by inverting `GameMap.mapGameTileToTilemapCoord`); `TileX`/`TileY`, colour, transparency and delay are 0. The `xoffset` argument is not exposed |

A file filter lists the sprite files (GM numbers, 0 to 1023) a registration wants. A paint of
any other file never reaches it, and a paint whose file no registration asked for costs one
table lookup. Pass `null` to receive every file, for example to record every paint of a
renderer you track.

### Tile paint passes

Call `PaintEvents.TryEnableTileGraphicPass` once during Unity startup if your
registration needs to distinguish construction geometry from visible tile art.
This opts the process into a shared, validated IL edit of the map renderer.
In each tile callback, check `TileGraphicPaint.Pass`. Vanilla stores a
`ConstructionReference` image for hit testing. A `VisibleTile` paint draws the
tile or its overlay. The reference may still contain the previous map record's
image while its replacement is being painted. A nonnull reference alone cannot
identify a visible preview.

The broker still delivers every matching paint. Calls outside the qualified
map renderer, and changed managed IL that the qualifier refuses, report
`Unknown`. A mod that needs the pass to change construction preview art should
leave that preview alone on `Unknown`. The pass is consumed by the matching
tile call and does not propagate to nested paints begun from a callback.

### Order and claims

Callbacks run in ascending `order`, then ordinal owner GUID, then registration ID. A
registration added while a paint is being dispatched takes effect from the next paint.

A registration that replaces the result of a paint calls `TryClaim` (`TryReplace` for the
chevron) first and changes the result only when it returns true. The first claim wins;
later registrations see `IsClaimed` and `ClaimedBy` and leave the result alone. Changes that
do not replace the result, such as a tint, need no claim and compose in order. A mod that
deliberately draws over another known mod's result uses `ClaimOver(thatOwnerGuid)`
(`ReplaceOver` for the chevron), which succeeds only while exactly that owner holds the claim.

Give exact-identity art (one unit, one building) a lower order than file-wide or theme art,
so the more specific art claims first. Two registrations of the same owner share the owner's
claim identity.

| Site | Who wins | How later registrations chain |
|---|---|---|
| `BodySprite` | The first claim takes the sprite and material | Tints apply in order on top; `ClaimOver` layers art over a named owner |
| `TileGraphic` | The first claim takes the tile image | Unclaiming registrations still see the final image |
| `Chevron` | The first `TryReplace` takes the returned sprite | `Result` shows the current sprite; `ReplaceOver` replaces a named owner's sprite |
| `TileColour` | No winner by default: each registration reads and writes the current colour in order | A claim marks exclusive use; others should skip while `IsClaimed` |
| Layers | The first claim takes the entry's renderer | As for `BodySprite` |

### Layer scope

Body paints inside a `GameMap.addUpdate*` call can learn which update encloses them through
`BodySpritePaint.Layer` (or `PaintEvents.CurrentLayer`): the layer, object ID, file and image
passed to the update. Only layers with at least one registration are tracked; register the
layer with a null callback when you need only the scope. The scope is per thread and is
restored when the update returns or throws.

For `BuildingAnim` and `WallFillin`, `LayerPaint.Visual` identifies the current draw-list entry
and `LayerPaint.Renderer` provides its sprite renderer, including updates that retain the
previous image. A pooled renderer may be reused by a new entry. Use the visual object's identity
when remembering a previous write. Both members can be null when the entry or its binding is
unavailable. A nested body paint on that renderer for the current file and image passes its
claim to the layer callbacks. A body claim from an earlier update has no effect on the current
dispatch. Consumers should still check the current sprite before replacing or restoring it.

### Restoring a native frame

`PaintEvents.CallOriginalBodySprite` paints beneath the broker: the game's method and the hooks
installed before the broker run, registrations are not notified. Use it to give a pooled
renderer its native frame back when your identity leaves it. Calling
`SpriteMapping.SetBodySprite` instead repaints through every registration.

### Failures and refusal

A throwing callback is counted (`GetCallbackFailures`). The broker restores the full paint
value, including earlier claims and chevron replacements, before running the next registration.
Writes to Unity objects persist. Repeated failures are logged at exponentially spaced counts.
An exception from the game's method propagates and skips the callbacks.

Registration returns false with a reason when the arguments are invalid, the owner/ID pair is
taken, or the site cannot be installed. `PAINT_SITE_REFUSED` records installation refusals
such as a changed signature or a suspected foreign detour. Leave a refused site alone and
review its diagnostic before considering a different integration. A later registration retries.
`GetStatus` reports `Dormant`, `Installed` or `Unavailable: reason`.

## Limitations

- Painting is local presentation. Never change simulation state or send packets from a
  callback; peers paint independently.
- The broker does not resolve unit identity. Keep your own renderer bindings, for example from
  Script Extender's unit visual events.
- Callbacks run after the game's method; there is no veto or replacement of the game's paint
  itself.
- There is no unregistration and no replay.
- MonoMod places hooks by installation time: a hook another mod installs on the same method
  after the broker runs around the broker, and one installed before it runs beneath it. Mods
  that keep their own hooks are not ordered against registrations.
- A paint started from inside a callback is dispatched like any other paint. Do not repaint
  the same renderer from its own callback.
- SkinTest verified the building tile and construction preview passes in a running game,
  including preservation of the game's construction hit-test sprite. Broker composition
  with Script Extender body materials and frame-time effects still need measurement.

## Implementation

Each site is a static class in [PaintSites.cs](../src/Presentation/Paint/PaintSites.cs) with
one MonoMod `Hook` from the game method to a static method. Static hook methods avoid the
per-call target lookup MonoMod generates for instance hooks. The hook calls the original
through a trampoline kept in a static field, reads the site's registration table (one volatile
field, indexed by sprite file, rebuilt and republished on each registration) and returns when
the entry for that file is empty. Otherwise a separate method that is never inlined builds the
paint value on the stack and calls each registration through its delegate. Keeping that value
out of the hook method matters: a struct holding references is zeroed in the prologue of the
method that declares it, on every call.

The claim state inside each paint value stores registration positions as integers. The dispatcher
copies the value to a local before each callback and restores that copy if the callback throws.
This protects the request, claim and replacement even when a failed callback overwrites the
whole value. The copy is on the observed path, after the check for matching registrations.
Layer sites save and restore a thread-static scope around the original call. Normal dispatch
uses no heap allocation or lock of its own.

### Installation guard

[PaintSiteGuard.cs](../src/Presentation/Paint/PaintSiteGuard.cs) checks a site before its hook
is installed:

1. The method has the exact declaring type, name, static or instance form, return type and
   parameter types the site was written for.
2. The native-site registry seam (`PaintSiteGuard.OwnershipVeto`) has no objection. It is
   unset until a registry can name an exclusive owner of a managed method.
3. The guard looks for an unexpected redirect. On Mono, when no applied MonoMod detour is
   known, an unreadable entry or a recognized jump at its start causes refusal. A positive
   MonoMod count permits composition with the existing chain. Modifying the entry outside
   MonoMod can leave that count unchanged, so this check cannot establish exclusive ownership
   or detect every mixed chain. Script Extender uses MonoMod on `SetBodySprite` and
   `setTileColour`, and HarmonyX patches apply through `ILHook`s. On .NET Framework and
   CoreCLR (test hosts), a stable entry may itself be a jump stub, so the Mono jump check
   does not apply.

`PAINT_SITE_READY` logs the MonoMod detour count, the runtime and whether the entry jumps.

### Measurements

The historical timing figures below predate full paint-value rollback. The same performance
tests cover the current dispatcher.

`PaintPerformanceTests` binds sites to static stand-ins with the game methods' parameters and
an identical trivial body, and compares them with today's consumer pattern on the same host:
a static MonoMod hook that calls its trampoline and then filters the paint (renderer-binding
dictionary lookup and covered-file check for body sprites, a file/image check for tiles, a
flag and grid check for tile colour). Broker variants run the same filter as registrations.
Paints use a file nobody covers, so the consumer work is the common early return. 64-bit
.NET Framework 4.8.1 test host, 20000 warm-up calls, eleven rounds of 200000 calls with the
variants alternating in rotating order; values are medians in ns per call across three runs.

| Variant | APIShared optimized | APIShared without Optimize |
|---|---:|---:|
| Plain call, no hook | 1.2 to 1.5 | 2.0 |
| Site bound, no registration (dormant) | 1.3 to 1.7 | 2.0 |
| One consumer hook | 13.3 to 14.4 | 17.9 |
| Broker, one registration for another file | 8.7 to 9.6 | 27.1 |
| Broker, one registration receiving the paint | 29.2 to 30.7 | 82.1 |
| Eight consumer hooks | 167 to 181 | 168 |
| Broker, eight registrations | 102 to 107 | 201 |
| Two tile hooks | 12.9 to 14.5 | 17.1 |
| Broker, two tile registrations (one receives the paint) | 18.6 to 28.0 | 72.5 |
| One tile-colour hook | 11.6 to 12.4 | 13.6 |
| Broker, one tile-colour registration | 24.3 to 27.5 | 88.4 |

Every broker and dormant variant allocated 0 bytes per call after warm-up (minimum of the
rounds, also asserted separately over five samples), and an IL test rejects allocations,
delegates and boxing in the compiled dispatch methods.

On this host the broker costs about 15 ns more than one direct hook for a paint a
registration receives, about 5 ns less for a paint it does not, and about 40 percent less than
eight hooks. The first column is the build these numbers are meant for. The second shows the
same code when `APIShared.csproj` sets no `Optimize` property: such builds mark the assembly
with `DebuggableAttribute(DisableOptimizations)` and the .NET Framework JIT then compiles all
of APIShared unoptimized. Whether Unity's Mono honours that attribute was not verified. Mono,
the real game methods, Unity's renderer property costs and real consumer callbacks are outside
these measurements; they are not an FPS measurement. Timing bounds are asserted only for an
optimized build (`-p:Optimize=true`), as regression guards.

### Cost of one receiving registration

`PaintCostBreakdownTests` adds the elements of the observed body-paint path one at a time,
each as a static hook on its own stand-in doing the same consumer work as above (same host,
optimized build, fifteen alternating rounds of 200000 calls, medians of two runs):

| Path | ns per call | Step |
|---|---:|---:|
| One consumer hook | 12.2 to 12.8 | |
| + out-of-line call with the paint's arguments | 14.9 to 15.5 | +2 to +3 |
| + a 16-byte value passed by reference | 15.1 to 15.3 | 0 |
| + the 56-byte `BodySpritePaint` passed by reference | 24.7 to 25.2 | +10 |
| + delegate call with failure isolation (a one-registration path) | 26.3 to 26.4 | +1 to +2 |
| Production site: table lookup, dispatch loop, claim marking | 29.4 to 29.5 | +3 |

Most of the difference is the paint value itself, independent of what the callback does. In
separate probes on the same host, by-reference values of 24 to 56 bytes all cost 10 to 13 ns
while 16 bytes cost nothing, which matches the .NET Framework x64 JIT zero-filling such locals
in the method prologue with a block fill above 16 bytes (not checked in disassembly). A dedicated
path for a site with exactly one registration (direct delegate, no table, no loop) removes
only the last 3 ns; it was measured against the table path, did not reach parity with a hook
and was not kept. Keeping the by-reference value at 16 bytes needs the request held elsewhere:
in a per-site static frame it measured 17 to 19 ns, but that is correct only if every paint of
a site happens on one thread, which the broker does not assume; a thread-static frame measured
23 to 28 ns, because the thread-static lookup costs what the block fill saves. The remaining
floor of any delegate-based dispatch is the out-of-line call and the delegate, about 3 to 5 ns
over a hook. How Mono initializes these locals was not measured.
