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
skipped or looks wrong (an unknown group, missing atlas files, a missing or ignored team-colour
mask, legacy manifest fields, a manifest that selects no player, a folder with only
`gebaeude.json`), the call returns true and `reason` lists the notes. The same notes are logged
once each; see [Warnings](#warnings).

The folder must exist where your plugin points: ship `LordVariantPackages` next to the plugin DLL
and resolve it from `Info.Location` (the example project copies it to its output folder). Register
from the plugin's `Awake`: the Script Extender's graphics group names are a static table that is
filled when that type is first accessed (static initializer; declare a `BepInDependency` on the
Script Extender), and the mission lifecycle is available at that point, so no later startup event
is needed.

Packages built in code use `LordGraphicVariants.TryRegister(ownerGuid, new LordVariantPackage(name,
selector, sprites, teamMasks), out reason)`. Key the sprite dictionary by GM file
and the actual image index in that file, as passed to `spriteLoader.GetGMSprite`. Atlas frame names
can use a group-local number. Folder registration handles that translation for you. Supply a
mask in `teamMasks` for every file the game draws with team colour (most units, flags and many
building animations); without one the service logs one warning per package and file and skips
those images. See [the world data used for selection](#owner-fallback). Sprites and
masks supplied in code remain owned by the caller and must live as long as the process. The
service owns the assets it loads from a folder and releases them if registration fails.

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
    anim_windmill/             team-colour building animation: atlas_m.png is needed too
      atlas.png
      atlas.json
      atlas_m.png
    body_archer/               block-compressed images: atlas.dds / atlas_m.dds
      atlas.dds                instead of the PNGs (see Block-compressed DDS)
      atlas.json
      atlas_m.dds
```

`TryRegisterPackageFolder` accepts a folder containing `package.json` or a parent folder with
one package per direct subfolder.

### Block-compressed DDS

Each image slot of a group, the colour atlas and the team-colour mask, may be a PNG or a
block-compressed DDS. The slots are chosen independently:

| Files in the group folder | Image that is loaded |
|---|---|
| `atlas.png` only | `atlas.png` |
| `atlas.dds` only | `atlas.dds` |
| both | `atlas.dds`; `atlas.png` is the fallback |

`atlas_m.png` and `atlas_m.dds` follow the same rule, so a group can combine a DDS colour atlas
with a lossless PNG mask. PNG is the default image format, while nobody creates a DDS by
accident: a DDS in the group folder is taken as the package's explicit choice. A PNG beside it
is kept as the fallback.

The colour atlas and the mask are chosen together. The service tries the atlases in order
(`atlas.dds`, then `atlas.png`) and, for each atlas that yields sprites, the masks in order
(`atlas_m.dds`, then `atlas_m.png`); the first mask of the same size as the atlas completes the
group. When no mask fits an atlas, that atlas is released and the next one is tried. A readable
4096x4096 `atlas.dds` beside a matching 2048x2048 `atlas.png` + `atlas_m.png` therefore loads
the PNG pair, and a stale or unsupported DDS cannot hide a working PNG. Each mask is read at most
once. The group is skipped only when no combination fits. A DDS that loads and fits but holds
other artwork than the PNG is used as it is; remove stale DDS files when the PNG changes.
`atlas.json` stays the same for both formats.

The DDS goes through the Script Extender's `TextureExtensions.LoadDds` and must meet its rules:

- Format BC1 (DXT1), BC3 (DXT5) or BC7. Other DDS formats are rejected; the group is skipped
  with a note and the Script Extender logs the format.
- Rows are stored bottom-up, the way Unity uploads textures. Tools that write top-down DDS need
  a vertical flip (texconv: `-vflip`); `atlas.json` rectangles keep their bottom-left origin.
- Alpha is straight (not premultiplied), as in the PNG.
- Mipmaps: a complete chain is used, an incomplete one is dropped to the base level. Atlases
  need none (texconv: `-m 1`).
- Block alignment: the formats compress 4x4 pixel blocks. Use a width and height divisible
  by 4. Frame rectangles need no alignment, but frames that share a block are compressed
  together; transparent padding between frames (or a 4-pixel grid) keeps colours from
  bleeding across their edges.
- The mask must have the atlas's size. Its colour channels mark the team-colour areas like in
  `atlas_m.png`; BC7 keeps them close enough, BC1 can shift soft edges. Keep `atlas_m.png` when
  the mask must stay exact.

The game keeps no CPU copy of a DDS texture. A BC7 atlas uses a quarter of the graphics memory of
the same PNG, which is decoded to 32 bits per pixel. Example conversion with texconv:
`texconv -f BC7_UNORM -m 1 -vflip -o <group folder> atlas.png`.

### package.json

All fields are optional. A manifest without a selector matches no player (registered, with a
warning). Wrongly typed fields, an unknown culture name or an `ownerRadius` outside 0 to 10
reject the package with a message.

| Field | Type | Meaning |
|---|---|---|
| `customLords` | string or array | Custom lord names, ordinal and case-sensitive |
| `aiLords` | string or array | Vanilla AI lord names such as `SK_ABBOT`, used for players without a custom lord name. `"*"` means all AI players. |
| `lordGraphicsTypes` | array of integers | Lord graphics types for AI players |
| `cultures` | array | `"European"` or `"NonEuropean"` (case-insensitive) |
| `allAi` | bool | Applies to every AI player |
| `includeHumans` | bool | Extends `allAi` and `cultures` to human players |
| `ownerRadius` | integer 0 to 10 | Opt-in ground colouring: unoccupied ground within this many tiles of a building takes the nearest building owner, from the shared [ground owner map](#ground-owner-map). 0 or absent: ground stays vanilla |
| `priority` | integer | Lower values are tried first within a selection stage, default 0 |
| `replaceExtenderOverrides` | bool | Allows this package to replace confirmed Script Extender overrides, default false |
| `description` | string | Free text for authors |

### Migrating gebaeude.json

Rename the manifest to `package.json` and use these equivalent fields.

| Old field | New field |
|---|---|
| `customLord` | `customLords` |
| `lord`, `lords` | `aiLords` |
| `lordTypen` | `lordGraphicsTypes` |
| `alleSpieler` | `includeHumans` |
| `beschreibung` | `description` |

`ownerRadius` was metadata in the preceding `develop` implementation. A positive value now
colours unoccupied ground near owned buildings, using the [prepared owner lookup](#ground-owner-map).
Set it to 0 or omit it to retain vanilla ground.

Packages built in code: the key of the `sprites` dictionary is now the actual slot in the GM
file's sprite table (the index `spriteLoader.GetGMSprite` takes), not the number in the sprite
name. Only groups that the game loads at a slot offset are affected; in vanilla that is
`tile_sea_shore` only: its images follow `tile_sea_new_01` in the shared GM file, so name
number 7 is slot 2167 + 7 (under the old key its images also collided with `tile_sea_new_01`
images of the same number). For every other group, including names that contain '-' or
spaces, the name number equals the slot, so existing keys stay valid. Re-key `tile_sea_shore`
sprites by slot, or build the package from a folder, where frame names are translated for you.

### Graphics groups and atlases

The subfolder name is the Script Extender's graphics group name (for example `tile_churches`,
`tile_buildings2`, `body_pikeman`); the service maps it to the sprite file. An unknown group name
is skipped with a note. `atlas.png` (or `atlas.dds`) and `atlas.json` follow the Script Extender atlas format:
`pixelsPerUnit` (default 64) and `frames` with `name`, `rect` (`x`, `y`, `w`, `h`, origin at the
bottom left) and `pivot` (`x`, `y`, default 0.5). Include the group name in the frame name, then
a space or dash and its local image number. The service resolves that combination to a live
GM slot when the sprite tables are ready. For example, `tile_sea_new_01 7` and
`tile_sea_shore 7` use distinct slots in the same GM file. Frames with invalid names or
rectangles are skipped.

On the audited game image, the service matches supported paint requests to their GM slots.
A sprite repeated at another slot keeps its original frame mapping only when the same
object still occupies its canonical slot. A draw of the appended alias stays unchanged.
Conflicting frame observations are skipped. The existing readiness refresh detects
replacement tables or rows on the same loader. During painting, an audited replacement
also requires the observed sprite at the requested slot. Draw paths without an audited
slot use unique sprite identity.

A replacement sprite is used for both the normal and the alternate frame of its image. A trailing
`x` and leading zeroes in the frame number are ignored. If the atlas supplies both names, the
first valid frame takes precedence.

Unit groups (`body_*`) need `atlas_m.png` (or `atlas_m.dds`), the team-colour mask. A unit group without one is
skipped with a warning, as is a mask that cannot be read or differs in size from the atlas.

Other groups need `atlas_m.png` (or `atlas_m.dds`) when the game draws their file with team colour. That covers
many building animations (for example `anim_windmill`, `anim_stables`, `anim_inn`,
`anim_market`, `anim_baker`, `anim_flags`, `anim_woodcutter`, `anim_quarry`) and the flags
`anim_crusader_flag` and `anim_arab_flag`. Such a group without a mask is kept but noted
("uses team colour; add atlas_m.png (or atlas_m.dds) or the images are skipped"); its images stay vanilla. A
mask beside a group drawn without team colour (building and ground tiles, chevrons, walls,
`anim_castle`, `anim_buildings2`, `anim_goods` and other plain animations) is ignored with a
note. The classification follows the game's sprite loader (`plainShader` per file). Trees use a
foliage material and are not supported.

A package can supply one masked atlas per GM file, because the file's frames must share the same
team-colour mask.

APIShared uploads folder-loaded atlases and team-colour masks without retaining a CPU pixel copy.
These textures have `isReadable == false`. Use GPU readback to inspect the rendered texture,
or decode the source PNG separately if you only need the original pixels.

### Warnings

Registration reports these once per package (and file where relevant) without refusing the
package:

| Situation | Note |
|---|---|
| `package.json` selects no player | `package.json selects no player; set customLords, aiLords, lordGraphicsTypes, cultures or allAi.` |
| Legacy field names in `package.json` | Lists each field with its replacement, for example `"lord" (use "aiLords")`; the fields stay unread |
| Folder with `gebaeude.json` but no `package.json` | `gebaeude.json is no longer read; rename it to package.json and rename its fields (...)`; the folder is skipped |
| Team-colour group or file without a mask | `... uses team colour; add atlas_m.png (or atlas_m.dds) or the images are skipped.` |
| Mask beside a group drawn without team colour | `atlas_m.png ignored, the game draws this group without team colour.` (names the mask file that was found) |

These notes concern a single group and name the file that was actually chosen, PNG or DDS:

| Situation | Note |
|---|---|
| No colour atlas or no `atlas.json` | `<group>: atlas.png (or atlas.dds) or atlas.json missing, skipped.` |
| Unit group without a mask | `<group>: unit group without team-colour mask atlas_m.png (or atlas_m.dds) skipped.` |
| Colour atlas unreadable, or no frame fits | `<group>: no sprite could be loaded from atlas.dds (a DDS must be BC1, BC3 or BC7; see the Script Extender log for the reason)`; the hint is added for DDS files only |
| DDS atlas unreadable, PNG beside it | `<group>: no sprite could be loaded from atlas.dds (...); trying atlas.png instead.` |
| A mask does not fit the atlas, another mask is left | `<group>: atlas_m.dds must be readable and match the atlas size (...); trying atlas_m.png.` |
| No mask fits the atlas, another atlas is left | `<group>: atlas_m.png must be readable and match the atlas size (atlas.dds is 4096x4096, the mask 2048x2048); trying atlas.png instead.` |
| No combination fits | the last note ends in `; group skipped.` |

A `trying ...` note alone does not mean a problem with the result: when a later combination fits,
the group loads with it. Check for `group skipped.` to find groups that were dropped.

## Selection order

For each player, the packages whose selector matches are tried in this order:

1. Custom lord name (`customLords`).
2. Vanilla AI lord (`aiLords`), only for players without a custom lord name.
3. Lord graphics type (`lordGraphicsTypes`), AI players only.
4. Culture (`cultures`), only when the culture is known; humans only with `includeHumans`.
5. All AI players (`allAi`); humans only with `includeHumans`.

Within a stage, lower numeric priority comes first, followed by ordinal owner GUID and package
name. A package appears at most once. For each painted image, the first eligible package in this
order that can supply the image wins. A missing image or required team-colour mask falls through
to the next package. Choices are cached per player and
cleared at mission start and end. A lord identity that could not be read completely (a failed
read, or a culture that is still Unknown because the lord has not spawned) is probed again after
60 frames; until then, stages that need the missing information do not match, so the player keeps
the vanilla graphics unless an earlier stage matched.

## Owner fallback

Lord selection uses a unit's controlling player or the confirmed owner of a building,
free-standing wall or registered stockpile surface. A wall-filler uses the two confirmed
walls that produce it. By default a matching package can replace the filler when both
owners are the same known player. `WithWallCornerOwner` returns a package with a different
rule. Return zero to leave the current image available to other packages. Changes
to the contributing owners are read on paint. A native owner change alone need
not repaint an existing filler.

Code packages can use `LordVariantPackage.CreateForTiles` to select from tile facts rather
than player identity. A package for every stockpile can compare
`BuildingType` with `eStructs.STRUCT_GOODS_YARD`. Matching lord packages have precedence.
Within the same selector stage, priority, owner GUID and package name decide order.

A code package's optional `resolveOwner` can return a prepared owner for unoccupied
background tiles. The callback runs during paint. Compute area rules separately using
world state and publish a lookup that can be read without waiting on the simulation.
Without `resolveOwner`, a package with `ownerRadius` above 0 and ground or building tile
images uses the shared [ground owner map](#ground-owner-map) of that radius.
Building animations and wall fill-ins report current tilemap coordinates. The service
converts these to game tiles for world reads.

## Ground owner map

An active package with a positive `ownerRadius` and ground or building tile art requests
the shared [prepared ground owner lookup](MISSION_LIFECYCLE.md#prepared-ground-owner-lookup).
A code package's `resolveOwner` takes precedence. Tile-fact packages use their own
predicate. Switching a package owner off releases its request; switching it back on
acquires a fresh request.

The standard lookup covers unoccupied background. A tie between different owners,
an out-of-range tile or a lookup awaiting its first table leaves the ground vanilla.
Image changes appear when the game next repaints the tile. Completing a scan does not
force a repaint. For custom territory rules, use
[`TryFindBuildingsNearTile`](MISSION_LIFECYCLE.md#read-tiles-nearby-buildings-and-wall-corners) to collect
world facts outside paint and publish a lookup for `resolveOwner`.

## Sprite index startup diagnostics

When the service builds a sprite index, it logs the number of resource paths and
sprites, the time spent loading and collecting resource sprites (`resourcesMs`),
and the time spent identifying and indexing the GM entries (`indexMs`). These
timings describe the one-time build for the current sprite loader. Paint
callbacks use the prepared index.

## Switching packages off

`LordGraphicVariants.TrySetActive(ownerGuid, false, out reason)` switches all packages of an owner
off; `true` switches them on again. Inactive packages are skipped by every paint. Images they already replaced change back when the game repaints them.
Packages the owner registers later start in the owner's current state. The call returns false for
an owner without registered packages. Registrations themselves are never removed.

## Paint sites

The service registers at `LordGraphicVariants.PaintOrder` (100) on these [paint sites](PAINT.md),
only for the sprite files its packages cover:

| Site | What is replaced |
|---|---|
| `TileGraphic` | Building and ground tile images, only in the `VisibleTile` pass (the shared tile-pass edit is enabled at the first registration of a package with `tile_*` files). Construction reference images and `Unknown` passes are left alone |
| `Chevron` | The chevron sprite, through `TryReplace` |
| `BuildingAnimLayer` | Building animations: the renderer's sprite, with the team-colour material of the package's mask for team-colour files |
| `WallFillinLayer` | Wall fill-ins (file 54): the renderer's sprite |
| `BodySprite` | Unit bodies, with a team-colour material built from the package's mask. Supplies the layer callbacks with sprite context for building animations and fill-ins |

Order 100 places the service after exact-identity art at the default order 0 and before
file-wide themes with larger orders.

## Claim behaviour

The service is conservative about what it replaces:

- A package replaces vanilla art by default. Set `replaceExtenderOverrides` to true in the
  manifest or package constructor to also allow confirmed Script Extender overrides. Sprite
  identity and the Extender material registry establish origin. Art of unknown origin is kept.
- Atlas optimizers can report visually equivalent repacks with `TryRegisterSpriteRepack`.
  Call it on the Unity main thread after committing the sprite and material tables, before
  the first mission attempt. Pass the original and replacement sprite objects. APIShared
  checks the exact source against the game's loaded resources and recognizes only the matching
  replacement objects in the current loader's tables. Existing lord graphic packages refresh
  their frame mappings immediately. The automation sprite query continues to report original
  resource objects as Vanilla.
- It claims before replacing and never replaces over claims by registrations with a lower order,
  which run before it. A paint already claimed by them is left untouched, including layer entries
  whose nested body paint another registration claimed. Claims are cooperative: a mod that hooks
  the draw methods itself can still change the result.
- It never changes construction reference tiles or simulation state.

## Limitations

- Painting is local presentation: every peer draws its own view and nothing is synchronized.
- An override is eligible only when the service can prepare a compatible material for the
  replacement. Any required team-colour mask must accompany the replacement atlas.
- Units already on screen when a game is loaded stay vanilla until their next frame change: the
  service learns renderer-to-unit bindings from unit visual events and does not repaint from
  inside an event.
- Unit groups without `atlas_m.png` or `atlas_m.dds` are skipped; unit files without a mask are skipped at paint
  time with one warning per package and file. Team-colour animation files without a mask are
  warned about once per package and file at registration and stay vanilla.
- Plain unit files (for example `body_siege_tower`, `body_fire`) still need a mask, because the
  unit paint always applies a team-colour material. Tree files are not supported.
- The team-colour classification is a table taken from the game's sprite loader; a game update
  that changes a file's material needs a table update.
- Registration, lifecycle setup and paint resolution assume the Unity main thread. Call
  `TryRegisterPackageFolder` and `TryRegister` from there. Only the mission start and end
  notifications may arrive on another thread; they merely advance a generation that the main
  thread applies on its next access.
- Registrations last for the process; there is no unregistration (see
  [Switching packages off](#switching-packages-off)), and a package name is unique per owner GUID.
- Walls, fill-ins and ground without a matching owner retain the game or Extender graphics.
- When the sprite tables or a named frame are unavailable, the service keeps the current image.
- A refused registration (for example a paint site that cannot be installed) returns false with a
  reason and leaves the vanilla graphics in place; a later registration retries unavailable sites.

## Original contribution's live acceptance

CrynCara reported a running-game check for the original PR on 2026-11-29 (CrusaderDE.dll SHA-256
`FBCB9319…2831E2`, Script Extender 2.14.1, offline skirmish with AI lords only, a test plugin
registering one package from `Awake` for the custom lord "Bischof" and `SK_ABBOT` with nine
`tile_buildings2` images of a well):

- Registration from `Awake` succeeded without warnings; no sprite-name or group-name warning was
  logged.
- The custom lord's wells were drawn with the package images while Saladin's wells stayed
  vanilla in the same mission (building tiles, `VisibleTile` pass).
- The replacement stayed correct in all four view rotations.
- The same result held in a second, newly started mission of the same session.

## Follow-up acceptance

The workspace UiAcceptance scenarios cover these live cases in offline skirmishes.

- `SP-lord-variant-overrides` checks Atlas and single-image Script Extender overrides,
  preserves them by default, replaces them with opt-in in all four views, and checks
  the replacements again after loading a save.
- `SP-lord-variant-world` checks stockpile sectors and connectors, on-demand nearby
  buildings, a stockpile graphics package, and same- and mixed-owner wall corners.
  It compares both corner rules against the original sprite in each of the four views.
- `SP-lord-variant-team-colour` observes two live windmill animations and reuses their
  frames with two controlled palette inputs. It compares the replacement renderer
  with the original tint and checks the imported atlas and mask.
- `SP-lord-variant-performance` records frame time with 25 visible wells and switches
  the variant off, on and off in one mission. Sprite-index diagnostics separately time
  resource collection and indexing.
- `SP-skin-compatibility` and `SP-skin-visual` exercise another consumer through
  the shared paint hooks, including build preview and animation ownership.

The runtime and core tests also cover the slot calculations, aliases and paint claims.
The live timings describe the tested scenes and installation.
