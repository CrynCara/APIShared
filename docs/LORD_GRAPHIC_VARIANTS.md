# Lord graphic variants

`APIShared.Presentation.LordGraphicVariants` draws different building, wall, ground, animation
and unit graphics per lord. A mod registers one or more packages of replacement sprites and
says which players each package applies to (a custom lord name, a vanilla AI lord, a lord
graphics type, a culture, or all AI players). The service decides per player which package
wins and draws the sprites through the shared [paint sites](PAINT.md); it installs no hook of
its own and never changes simulation state.

Contracts are documented at the declarations in
[LordGraphicVariants.cs](../src/Presentation/LordVariants/LordGraphicVariants.cs) (entry points and
`LordVariantPackage`) and
[LordGraphicVariantContracts.cs](../src/Presentation/LordVariants/LordGraphicVariantContracts.cs)
(`LordVariantSelector`, `LordCulture`). The compiled
[LordGraphicVariantExample](../examples/ThirdPartyMod/LordGraphicVariantExample.cs) registers the
[example package](../examples/ThirdPartyMod/LordVariantPackages/ExamplePlaceholder/package.json)
(generated placeholder blocks) with a diagnostic. Not in packages up to 0.79.2; check the package
you require.

## Quick start

1. Create a folder with one subfolder per package. Each package holds a `package.json` and one
   subfolder per graphics group (see [Package format](#package-format)).
2. Register the folder once during plugin startup, on the Unity main thread:

```csharp
string packages = Path.Combine(pluginFolder, "LordVariantPackages");
if (LordGraphicVariants.TryRegisterPackageFolder(MyPlugin.Guid, packages, out string reason))
{
    if (reason.Length > 0) Log("Lord graphic variants registered with notes: " + reason);
}
else Log("Lord graphic variants unavailable: " + reason);
```

`reason` is empty on full success. When at least one package registered but something else was
skipped (an unknown group, missing atlas files, a unit group without a team-colour mask), the
call returns true and `reason` lists what was skipped. The same notes are logged once each.

The folder must exist where your plugin points: ship `LordVariantPackages` next to the plugin DLL
and resolve it from `Info.Location` (the example project copies it to its output folder). Register
from the plugin's `Awake`: the Script Extender's graphics group names are a static table that is
filled when that type is first accessed (static initializer; declare a `BepInDependency` on the
Script Extender), and the mission lifecycle is available at that point, so no later startup event
is needed.

Packages built in code use `LordGraphicVariants.TryRegister(ownerGuid, new LordVariantPackage(name,
selector, sprites, teamMasks, ownerRadius), out reason)`. The sprite dictionary is keyed by sprite
file (GM number) and the vanilla image number: the number at the end of the vanilla sprite's name,
as in Script Extender atlas frame names such as `tile_churches 676`. That is not necessarily
the index given to `spriteLoader.GetGMSprite`. Sprites of files outside 0..1023 are ignored with
one warning per package. Sprites and masks stay owned by the caller and must live as long as the
process; the service never destroys them. (Packages loaded from a folder are owned by the
service; when their registration is refused, their textures and sprites are destroyed.)

## Package format

```
LordVariantPackages/
  ExamplePlaceholder/          package name = folder name (unique per owner GUID)
    package.json               which players the package applies to
    tile_buildings2/           graphics group, named like the Script Extender group
      atlas.png
      atlas.json
    body_pikeman/              unit group: atlas_m.png is required
      atlas.png
      atlas.json
      atlas_m.png              team-colour mask, laid out like atlas.png
```

`TryRegisterPackageFolder` accepts the package folder itself (when it contains `package.json`
or the legacy `gebaeude.json`) or a parent folder; then every direct subfolder with a manifest
is one package, in ordinal folder-name order.

### package.json

All fields are optional; a manifest without any selecting field matches no player. Wrongly typed
fields, an unknown culture name or an `ownerRadius` outside 0..10 reject the package with a
message.

| Field | Legacy name (`gebaeude.json`) | Type | Meaning |
|---|---|---|---|
| `customLords` | `customLord` | string or array | Custom lord names, ordinal and case-sensitive |
| `aiLords` | `lords`, `lord` | string or array | Vanilla AI lord names such as `SK_ABBOT`; only used for players without a custom lord name. `"*"` means all AI players |
| `lordGraphicsTypes` | `lordTypen` | array of integers | Lord graphics types; AI players only |
| `cultures` | | array | `"European"` or `"NonEuropean"` (case-insensitive) |
| `allAi` | | bool | Applies to every AI player |
| `includeHumans` | `alleSpieler` | bool | `allAi` and `cultures` then also cover human players |
| `ownerRadius` | | integer 0..10 | Owner fallback radius in tiles, default 3 (see [Owner fallback](#owner-fallback)); a legacy `gebaeude.json` without it uses 3 |
| `description` | `beschreibung` | string | Free text for authors |

Both spellings may appear in one file; the lists are merged.

### Graphics groups and atlases

The subfolder name is the Script Extender's graphics group name (for example `tile_churches`,
`tile_buildings2`, `body_pikeman`); the service maps it to the sprite file. An unknown group name
is skipped with a note. `atlas.png` and `atlas.json` follow the Script Extender atlas format:
`pixelsPerUnit` (default 64) and `frames` with `name`, `rect` (`x`, `y`, `w`, `h`, origin at the
bottom left) and `pivot` (`x`, `y`, default 0.5). The vanilla image a frame replaces is the
number after the last space or `-` in the frame name (a trailing `x` is ignored). Frames without
a usable name or rect are skipped with one warning per group.

A replacement sprite is used for both the normal and the alternate vanilla frame of its image.

Unit groups (`body_*`) need `atlas_m.png`, the team-colour mask. A unit group without one is
skipped with a warning, because the service draws unit sprites with a team-colour material built
from the mask. Other groups ignore a mask.

## Selection order

For each player, the packages whose selector matches are tried in this order:

1. Custom lord name (`customLords`).
2. Vanilla AI lord (`aiLords`), only for players without a custom lord name.
3. Lord graphics type (`lordGraphicsTypes`), AI players only.
4. Culture (`cultures`), only when the culture is known; humans only with `includeHumans`.
5. All AI players (`allAi`); humans only with `includeHumans`.

Inside one stage, registration order counts. A package appears at most once. For each painted
image, the first package in this order that has a variant for that image wins; an image missing
from the best package falls through to the next matching one. Choices are cached per player and
cleared at mission start and end. A lord identity that could not be read completely (a failed
read, or a culture that is still Unknown because the lord has not spawned) is probed again after
60 frames; until then, stages that need the missing information do not match, so the player keeps
the vanilla graphics unless an earlier stage matched.

## Owner fallback

A paint belongs to a player:

- Units belong to their controlling player.
- Tiles, chevrons, building animations and wall fill-ins belong to the owner of the building
  on their game tile.
- Without a building owner on the tile (a wall, a fill-in, ground beside a building), the nearest
  building owner on the rings around it counts, nearest ring first. Each ring is scanned by rows,
  then by columns, and only its border points count. Only building owners count, not tile or wall
  ownership.

The radius is set per package (`ownerRadius` in `package.json`, the `ownerRadius` constructor
argument of `LordVariantPackage`): default 3, 0..10, 0 disables the fallback for that package.
The search looks as far as the largest radius of all active packages, and the owner it finds
counts only when its ring lies within that owner's radius: the largest `ownerRadius` among the
active packages that apply to that player (all of them, not only the one that finally draws the
image). Tiles farther away stay vanilla. Building animations and wall fill-ins report tilemap
coordinates of the current view rotation; the service converts them back to game tiles before
looking up the owner.

## Switching packages off

`LordGraphicVariants.TrySetActive(ownerGuid, false, out reason)` switches all packages of an owner
off; `true` switches them on again. Inactive packages are skipped by every paint and no longer
widen the owner search; images they already replaced change back when the game repaints them.
Packages the owner registers later start in the owner's current state. The call returns false for
an owner without registered packages. Registrations themselves are never removed.

## Paint sites

The service registers at `LordGraphicVariants.PaintOrder` (100) on these [paint sites](PAINT.md),
only for the sprite files its packages cover:

| Site | What is replaced |
|---|---|
| `TileGraphic` | Building and ground tile images, only in the `VisibleTile` pass (the shared tile-pass edit is enabled at the first registration of a package with `tile_*` files). Construction reference images and `Unknown` passes are left alone |
| `Chevron` | The chevron sprite, through `TryReplace` |
| `BuildingAnimLayer` | Building animations: the renderer's sprite |
| `WallFillinLayer` | Wall fill-ins (file 54): the renderer's sprite |
| `BodySprite` | Unit bodies, with a team-colour material built from the package's mask. Also records the vanilla sprite shown inside building animation and fill-in updates, so the layer callback can swap it |

Order 100 places the service after exact-identity art at the default order 0 and before
file-wide themes with larger orders.

## Claim behaviour

The service is conservative about what it replaces:

- It replaces only what is still a vanilla sprite. The sprite currently drawn is compared by
  identity with the game's sprites of that file, so art that another mod already changed stays.
- It claims before replacing and never replaces over claims by registrations with a lower order,
  which run before it. A paint already claimed by them is left untouched, including layer entries
  whose nested body paint another registration claimed. Claims are cooperative: a mod that hooks
  the draw methods itself can still change the result.
- It never changes construction reference tiles or simulation state.

## Limitations

- Painting is local presentation: every peer draws its own view and nothing is synchronized.
- Layers (building animations, wall fill-ins) swap the sprite only, not the material; they keep
  their vanilla material.
- Units already on screen when a game is loaded stay vanilla until their next frame change: the
  service learns renderer-to-unit bindings from unit visual events and does not repaint from
  inside an event.
- Unit groups without `atlas_m.png` are skipped; unit files without a mask are skipped at paint
  time with one warning per package and file.
- Registration, lifecycle setup and paint resolution assume the Unity main thread. Call
  `TryRegisterPackageFolder` and `TryRegister` from there. Only the mission start and end
  notifications may arrive on another thread; they merely advance a generation that the main
  thread applies on its next access.
- Registrations last for the process; there is no unregistration (see
  [Switching packages off](#switching-packages-off)), and a package name is unique per owner GUID.
- Walls, fill-ins and ground without a building of their own that lie farther than the owner's
  `ownerRadius` from any building stay vanilla.
- Failures of a paint callback leave the vanilla image and are logged once per paint site.
- When the sprite loader's sprite arrays cannot be read, the graphics stay vanilla; the read is
  retried every 30 frames and the cause is logged once.
- The vanilla sprite of an image is found by the number in its name. If no sprite name of a file
  matches its group, the service falls back to the image index as a best effort and logs one
  warning.
- A refused registration (for example a paint site that cannot be installed) returns false with a
  reason and leaves the vanilla graphics in place; a later registration retries unavailable sites.
- Not yet verified in a running game (see below).

## Live acceptance

Verified in a running game on 2026-11-29 (CrusaderDE.dll SHA-256 `FBCB9319…2831E2`, Script
Extender 2.14.1, offline skirmish with AI lords only, a test plugin registering one package from
`Awake` for the custom lord "Bischof" and `SK_ABBOT` with nine `tile_buildings2` images of a
well):

- Registration from `Awake` succeeded without warnings; no sprite-name or group-name warning was
  logged.
- The custom lord's wells were drawn with the package images while Saladin's wells stayed
  vanilla in the same mission (building tiles, `VisibleTile` pass).
- The replacement stayed correct in all four view rotations.
- The same result held in a second, newly started mission of the same session.

## Unverified live acceptance

The service is covered by unit tests against the production paint-site code with a fake game
world. The following has not been verified in a running game yet:

- Team colour: unit sprites drawn with the package mask and the `Unlit/TeamColour` material,
  including chop feet and transparency; building animations and fill-ins keep their vanilla
  material.
- Sprite-name and group matching for files other than `tile_buildings2`, and the frame numbers
  of unit bodies (drawn as image - 1), light tiles and alternate frames.
- Chevrons (wall sides) and units with package images.
- Wall fill-in and building animation owners in all four view rotations, including a rotation
  during a mission.
- Load timing with a loaded savegame.
- Performance: frame time with many walls, animations and units on screen.
