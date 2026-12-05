# Procedural terrain materials (L4)

Texture-free ground materials for the land mesh. The material block itself
samples no textures: everything is generated from tile-space or pixel-space
metres, with no image files, model, sidecar or UO data in this lab. The in-game
wrapper reads only the native land texture's alpha, so the isometric diamond
survives. The
shared material block lives in `terrain_materials.gdshaderinc`; two shaders
include it:

| file | what it draws |
|---|---|
| `terrain_materials.gdshader` | the 3x2 material grid probe (offscreen PNG) |
| `procedural_land.gdshader` | the in-game canvas land proof (chunk mesh) |

This is an L4 experiment. It is compiled only by a Debug build with
`GuoLabs=true`, is never part of an export, and is off by default.

## In-game proof (canvas world)

The default desktop client draws land through Depth World (RD), which does not
reach the canvas mesh seam. The procedural land material therefore only draws
in the canvas world: start with `--canvas-world`, or on Compatibility. The
Depth World port is later work.

Build and run from the repository root:

```text
dotnet build godot/GUO/GUO.csproj -c Debug -p:GuoLabs=true
godot-console --path godot/GUO -- --canvas-world
```

or:

```text
launchers\game\play.bat --canvas-world
```

Then, in the client:

```text
-uoplandshader on
```

| command | effect |
|---|---|
| `-uoplandshader on` | borrow the batcher's mesh material, swap in the procedural shader, set uniforms; leave `LandMaterial` null |
| `-uoplandshader off` | restore the mesh material's original shader, dispose loose materials, go back to native land |
| `-uoplandshader status` | render path, mesh-material/batcher state, loose materials, debug, world scale |
| `-uoplandshader doctor` | shader and include presence, batcher, classifier mapping |
| `-uoplandshader audit` | count mesh vs loose, flat vs stretched, and material ids |
| `-uoplandshader debug` | toggle flat red / stretched blue / native magenta tinting |
| `-uoplandshader scale <m/tile>` | set the mesh `world_scale`, clamped 0.25..4.0 metres per tile |
| `-uoplandshader transition on\|off\|<band>` | soft material transitions; band clamped 0..0.35 |
| `-uoplandshader exposure <0.5..2.5>` | final exposure multiplier |
| `-uoplandshader light <0.2..2.5>` | direct light energy |
| `-uoplandshader detail <0..2>` | highest-frequency detail/LOD scale |
| `-uoplandshader normal <0..2>` | height-to-normal strength |
| `-uoplandshader moisture <-1..1>` | wet/dark patch bias |
| `-uoplandshader roughness <0.2..2>` | roughness multiplier |
| `-uoplandshader specular <0..3>` | specular/f0 multiplier |
| `-uoplandshader height <0..2>` | height/cavity AO strength |
| `-uoplandshader gamelight <0..1>` | blend the light-only game sample |
| `-uoplandshader gump` | toggle the small status overlay |
| `-uoplandshader` | toggle |

With no argument it toggles. The command and the Options row register through
`LabsRegistration.cs`. Every tuning value is session-only: it is not written to
the profile and resets on restart. `status` and the gump echo the current
values; a change is applied to the borrowed batcher mesh material and to every
live loose material through `SetOnAllMaterials`.

### How the material id reaches the shader

1. `ChunkMesh.TryAddLand` classifies `land.OriginalGraphic` (not the seasonal
   `Graphic`) and writes the shader material id to
   `Land.Vertices[idx].MaterialId`, for flat, stretched, themed-variant and HD
   branches.
2. **Bit 4** marks stretched land: raw values 16..21 are materials 0..5 on a
   stretched tile. Native stays exactly 255. The shader masks `raw & 15` for
   the id and reads bit 4 for the debug tint.
3. `MeshLayer.Write` writes `MaterialId` into `CUSTOM0.w` of every vertex.
4. The lab borrows `UltimaBatcher2D.MeshMaterial` (Labs-only accessor),
   saves its original shader, installs `procedural_land.gdshader` and applies
   the uniforms. `LandMaterial` stays null, so `DrawMeshLayer` uses
   `_meshMaterial` in its original canvas item order, underneath the additive
   light pass. `DrawMeshSprite` for covering land inherits the same shader. The
   old `LandMaterial` hook remains for synthetic probes but the lab never sets
   it.
5. `procedural_land.gdshader` reads `CUSTOM0.w` as `land_material`, takes
   `VERTEX` as `world_px`, and either shades the material or, for 255, runs the
   ordinary native hue/light path (`uo_shade`).

### Shared mesh material and the light pass

The lab used to create a new `ShaderMaterial` and attach it through
`LandMaterial`. That material became a new canvas item created during the world
draw, after the additive lamp/cursor-light pass, so the land covered the light
instead of receiving it. The default `_meshMaterial` item already sits under the
light pass.

The lab now swaps the shader on `batcher.MeshMaterial` and leaves
`batcher.LandMaterial` null. The chunk meshes keep the same canvas items and
item order, and the additive light pass brightens the procedural land exactly
as it brightens native land. `off` restores the saved shader and resets the
procedural uniforms; the batcher's material is never disposed by the lab.
`Pump` re-adopts the new mesh material after a batcher recreation.

`get_light()` is still only the terrain-shadow scalar; it is not a sample of
the additive light target. The item order is the fix. Loose flat per-class
materials remain separate canvas items and may still draw over the light pass;
the main chunk land is fixed first.

The id is written on every chunk build in a Labs build, so turning the lab on
or off never needs a chunk rebuild. No per-frame classification runs. A chunk
built before this classifier existed keeps its old id until it is rebuilt; a
restart builds every chunk again.

### Classification and fallbacks

`ProceduralLandMaterials` keeps the exact MapGen/TerrainVariants ranges and the
strict name path. For an Unknown/transition tile it then tries, in order:

1. **TexID** — the land tile's `TexID` through the same `ClassOf` ranges, then
   a loose name check on the TexID's tiledata entry. Most transitions point at
   a base material texture.
2. **Loose name** — the graphic's own tiledata name, ignoring
   `transition`/`blend`/`edge`/`to` tokens but still recognising grass, dirt,
   sand, stone/rock, forest/jungle/tree, swamp/moss/bog, water/wet and
   snow/ice. Water is checked first so a shoreline name never becomes ground.
3. **Average colour** — the native 44x44 art for flat land, or the texmap for
   stretched land. The average of non-transparent pixels is compared with the
   dataset means: grass `(79,88,42)`, dirt `(84,69,48)`, sand `(151,131,94)`,
   stone `(87,82,67)`, forest `(57,76,36)`, moss `(60,72,29)`,
   water `(29,61,49)`, snow `(190,186,184)`.

Forest/moss map to grass, snow to rock, stone to cobblestone. Water is always
native. A tile with no texmap/art, or an average below ~3% luminance, stays
native, so void and cutout art is never painted as ground.

A real-data probe measures the representative transitions:

```text
tools\godot\godot-console.cmd --headless --path godot/GUO --quit-after 600 res://src/Labs/ProceduralTerrain/ProceduralLandClassifyProbe.tscn
```

It loads `UO_CLIENT_DATA` (default version `7.0.107.76`, language `enu`). With
the current install it found **195 of 196 transition ids mapped** (162 by
TexID, 0 by loose name, 33 by average colour), 1 native water and 0 native
void. Examples: `0x0033->2` (sand), `0x003B->0` (grass), `0x0079->1` (dirt). It
prints PASS for water native, void native, a grass/dirt transition mapped, the
custom road graphics, and the black void.

The average-colour fallback reads the loader's `0x00BBGGRR` pixels with red in
the low byte (the old code swapped red and blue). It compares normalised
chromaticity first plus a smaller luminance term, and only allows the Water
candidate for a cool average (`G >= R && B >= R`). That is why warm custom road
`0x3FF9` `(45.6,35.7,24.0)` and `0x3FF8` `(43.9,34.2,22.9)` map to Dirt
(material 1), while exact water `0xA8` and black void `0x0244` stay 255.

### Soft material transitions

`MeshQuad.NeighborMaterials` carries `(x+1, x-1, y+1, y-1)` material ids;
`MeshLayer` packs them into `CUSTOM1.xy` as two bytes per component
(`xp|xm<<8`, `yp|ym<<8`). `CUSTOM1.zw` is continuous tile space:
`tileX + localU`, `tileY + localV`, where local UV is recovered from the quad's
`UvRect` and corner UVs so an atlas subrect still yields 0..1. `CUSTOM2` is not
readable from a `canvas_item` shader (measured:
`SHADER ERROR: Unknown identifier in expression: 'CUSTOM2'`), so tile space
rides in `CUSTOM1.zw`. `ChunkMesh` sets `TileX/TileY` from `land.X/Y` and the
neighbour ids from the first `Land` on each adjacent tile's chain, using the
same full classifier; missing/water/void neighbours are 255. The transition
probe uses a 128x128 atlas subrect and proves both the neighbour ids and the
local UV.

`procedural_land.gdshader` uses:

```text
tile_uv  = CUSTOM1.zw
local_uv = fract(tile_uv)
p        = tile_uv * world_scale      (mesh domain, metres per tile)
p        = world_px * sprite_world_scale  (loose sprite, metres per pixel)
```

so the pattern follows the quad's UV/projection instead of a flat screen-plane
domain. Diamond edge distances use `local_uv`; the warp uses the same tile-space
`p`, so both sides of a shared edge warp identically. `shade_procedural` mixes
the land quad's normal (`CUSTOM0.xyz`) with the detail normal when
`tile_space` is true; flat `(0,0,1)` stays close to the old look, slopes shade
differently. Loose sprites keep `tile_space=false`, `sprite_world_scale=0.034`,
no transitions and the detail-only normal.

| uniform | default | purpose |
|---|---:|---|
| `transitions_enabled` | true | master switch; loose flat materials set it false |
| `transition_band` | 0.18 | band width in quad UV units, clamped 0..0.35 |
| `transition_warp` | 0.04 | world-space noise amplitude, clamped 0..0.15 |
| `tile_space` | true | mesh tile-space pattern; loose materials set false |
| `sprite_world_scale` | 0.034 | metres per canvas pixel for loose sprites |

For a quad local UV `(u,v)` the four diamond edge distances are
`1.5-(u+v)`, `(u+v)-0.5`, `0.5-(v-u)` and `0.5-(u-v)`. Each is warped by
`(fbm(p*2)-0.5)*transition_warp`, where `p` is tile-space world position, so
both sides of a shared edge use the same warp. The band weight is
`1 - smoothstep(0, band, max(d+w, 0))`; current weight is 1 and each active
neighbour adds its weight. The current material plus at most two strongest
neighbours are evaluated (three material evaluations maximum), then normalized.
Native 255 neighbours are skipped. At a shared edge both tiles see the same
pair and near-equal weights, giving the same 50/50 mix.

Live:

```text
-uoplandshader transition 0.18
-uoplandshader transition off
-uoplandshader transition on
```

`audit` and `status` print `transitions: on/off band=...`; loose flat materials
stay hard-edged.

Synthetic proof:

```text
tools\godot\godot-console.cmd --headless --path godot/GUO --quit-after 300 res://src/Labs/ProceduralTerrain/ProceduralLandTransitionProbe.tscn
```

It draws three adjacent diamonds (grass/dirt/cobblestone) at 1:1 and 4x, saves
`<repo>/build/procedural_land_transitions.png`
(`GUO_PROCEDURAL_LAND_TRANSITION_PROBE` overrides the path), and reports samples
between the pure material means plus a max-step smoothness metric. Last run:
1:1 grass/dirt blend 15/17 and dirt/cobble 15/17, 4x 24/25 and 22/25;
max luminance step 0.071/0.032.

### PBR shading and live tuning

`Surface` carries `albedo, height, ao, spec, gloss, roughness, metallic, f0,
wet`. Every material writes the new fields: grass/dirt/farm are dielectrics
around roughness 0.86-0.92 with f0 0.018-0.022, sand is smoother (0.62) with
f0 0.035 and a wet sheen, cobblestone is polished (0.48) at f0 0.045 and rock
is 0.78 at f0 0.030.
`metallic` is deliberately 0 for all six ground materials. `height` is in
metres; the land shader finite-differences it for the detail normal and for
cavity AO. `wet` darkens colour and raises specular/gloss where the material
computes a wet patch.

`shade_surface()` is a compact Cook-Torrance: GGX `D`, Smith-Schlick `G`,
Schlick `F`, `V` straight up, direct light from `light_direction` /
`light_color` / `light_energy`, and hemisphere ambient from `sky_color` /
`ground_color`. `ao` scales ambient diffuse and specular, and the direct term
is multiplied by `mix(0.60, 1.0, ao)` so crevices stay dark but do not lose
all direct light. A small albedo pedestal keeps the darkest cracks from pure
black.

The land shader mixes the terrain normal from `CUSTOM0.xyz` with the detail
normal (`0.65` / `0.55`) when `tile_space` is true, so flat land stays close to
the old look and slopes tilt the light. It then adds height-based cavity AO:
a point lower than its X/Y neighbours (`sx.height + sy.height - 2*s.height`)
darkens by up to 0.55, scaled by `height_strength`.

Parallax is deliberately not implemented. A 44 px land diamond has no
heightfield texture or depth prepass, the pattern is evaluated procedurally in
the fragment stage, and offsetting UVs would break the shared-edge transition
warp and the atlas-subrect alpha. Height still drives normals and cavity AO,
so the relief reads without a UV offset.

`gamelight` is an opt-in bridge to the client light, not a second lighting
model. `get_light()` is the land's terrain-shadow/normal scalar, divided by
`0.85355339` so flat land is 1.0; `game_light_mix` blends that one sample into
the already-shaded colour (`0` off, `1` full). The full day/night composite is
a separate screen target cleared in `GameScene.PrepareLightsRendering` and is
not readable per material, so this cannot reproduce night or ambient exactly.
Because it is light-only and off by default, the material's synthetic light is
not applied twice; turning it on dims by the game's terrain shadow once.

### Live client light

`ProceduralTerrainLab.Pump` reads the live controls every frame and pushes only
changed values to the main and loose materials; `on` does the same once at
enable:

| control | source | uniform | effect |
|---|---|---|---|
| UO+ Options, Sun / moon brightness (%) | `Profile.SpeedModeAmbientBrightness`, clamped 0..200, divided by 100 | `sun_moon_brightness` (0..2) | lab land: scales direct and ambient; 0% is true 0. On the classic and classic-realtime canvas targets the same slider scales the light-target ambient clear (0..2, true 0%); additive lamps are unchanged |
| ClassicUO Options, Light level (when custom light is enabled) | `Profile.UseCustomLightLevel`, `Profile.LightLevel`, `Profile.LightLevelType`, `World.Light.Overall`/`Personal` | `classic_light` (0.0625..1.0) | scales ambient only, using `IsometricLight`'s `0.03125` scale; off = 1.0 |
| Lighting panel, sun angle override | `Profile.SunAngleOverride`, `SunAzimuth`, `SunAltitude` | `light_direction` | uses `SunShadowProjection.FromAngles(azimuth, altitude)`; its shadow heading is negated for the towards-sun vector; off keeps the default `(-0.55, -0.62, 0.60)` |

`classic_light` is deliberately not applied to `get_light()`. That sample is a
separate terrain-shadow scalar, blended by `game_light_mix`; applying the
classic level to both would darken land twice when `gamelight` is on. Exposure,
roughness, specular and the other tuning multipliers stay independent. The
dynamic `light_direction` rotates the PBR sun only; `get_light()` keeps the
native UO light direction.

Moving the UO+ sun/moon slider now changes the lab land in `--canvas-world`,
even though the slider was introduced for the SpeedMode/Depth World light.
At 0% the lab land loses direct and ambient light, so it is black away from
lamps; 100–200% brightens both the shader ambient and the direct term. On the
canvas light paths (classic and classic realtime), the same slider also scales
the light target's ambient clear: 0% is true 0, 100% is unity, 200% is 2. This
is the canvas daylight/statics control; additive lamp sprites are unchanged.
The realtime path feeds the multiplier to `RealtimeLightField.Compute` and
includes it in the retained-target cache, so moving the slider redraws
immediately. At 200% the target and the lab shader both brighten, so very
bright highlights can clip. The ClassicUO light level changes the lab land only
while `UseCustomLightLevel` is enabled; with custom light off the uniform stays
1.0. Realtime lamps/cursor light are a separate light target and do light flat
floor statics (`Static floor light probe`).

`status`, `doctor`, `audit` and the gump print:

```text
lighting: sunmoon=1 classic=1 sunangle=default
```

or `sunangle=45/35` when the override is on.

`debug_view` selects a diagnostic output for the PBR sheet and leaves gameplay
at 0:

| value | output |
|---:|---|
| 0 | normal shaded material |
| 1 | detail/terrain normal (0..1) |
| 2 | material height (scaled 4x) |
| 3 | cavity-adjusted AO |
| 4 | roughness multiplier |
| 5 | specular/f0 |

Tuning is live and session-only (see the command table). The defaults are
`exposure=1.15`, `light=1.25`, `detail=1.0`, `normal=0.72`, `moisture=0.0`,
`roughness=1.0`, `specular=1.0`, `height=1.0`, `gamelight=0.0`. `status`
prints the tuning line and `gump` mirrors it.

### Loose flat land

A flat land tile that is not in a chunk mesh is drawn by
`LandView.DrawFlat` -> `EmitFlat` as an ordinary canvas sprite. It has no
`CUSTOM0.w`, so it would stay native even with the mesh material attached. The
lab creates one material per class 0..5 with `forced_material=<class>` and
`forced_stretched=false`; `MaterialFor(OriginalGraphic)` runs the same full
fallback classification and returns it (or null for water/void/native 255). The
result is cached per graphic so the per-frame loose draw does not reread art.
`LandView` passes the material to the new `UltimaBatcher2D.DrawLand`, which
draws that one sprite under the per-class material and cuts back to the
batcher's ordinary material.

Loose flat land only uses this on the canvas path. Depth World recovery replay
keeps its native ordered record (`ReplayOrderedFlatLand`), and the call site
also skips the lab material when `DepthWorldProbe.Enabled`.

### Merged land

`--merged-land`, `--merged-land=array` and `MergedCover` bypass
`DrawMeshLayer`/`DrawMeshSprite`, so flat land would stay native while the lab
is on. The lab saves their flags, then forces:

```text
MergedLand.Enabled = false
MergedLand.Array   = false
UltimaBatcher2D.MergedCover = false
```

and restores the saved values on `off`. No chunk rebuild is needed: the chunk
`MeshLayer` and its material ids remain, and `RenderLists` takes the
`DrawMeshLayer` path again. The pump re-forces the flags if another toggle
turns a merged path back on.

`DrawLandMesh` (the non-array merged path) also uses
`LandMaterial ?? _meshMaterial` as a safety, and `MergedLand.Put` copies each
quad's material id into `CUSTOM0.w`. `DrawLandArrayMesh` is deliberately not
hooked: its `CUSTOM0.w` is the atlas layer, so if it is ever called while the
lab is on it logs one warning and stays native. `status` and `doctor` print the
current and saved merged flags; `audit` prints the same plus the flat-mesh path
confirmation.

### Audit output

`-uoplandshader audit` walks every `Land` in `world.Map.GetUsedChunks()` and
prints, for example:

```text
Procedural land audit: land=19583 flat mesh=13463, flat loose=20, stretched mesh=6090, stretched loose=11
  merged=off (enabled/array/cover saved); flat mesh uses DrawMeshLayer/DrawMeshSprite -> batcher mesh material (under light pass)
  saved flags: enabled=True, array=True, ordered=False, cover=True
  materials 0:..., 1:..., 2:..., 3:..., 4:0, 5:..., 255:...
  native water=..., native void=...
  fallback mapped texid=..., name=..., colour=...
  native examples: 0x...
```

`native water` is every tile whose class is water (exact or fallback); `native
void` is a tile no fallback could name, with up to eight example graphic ids
for inspection. `fallback mapped` counts only fallbacks that produced a ground
material; a fallback that resolves to water is counted under native water.

This is the quick way to confirm whether the tile a user is looking at is
meshed, loose, stretched, or static (statics are not counted at all).

### Debug tint

`-uoplandshader debug` paints meshed flat land red, meshed stretched land blue
and meshed native tiles magenta. Loose flat land uses its class material, so it
is red. Loose water/unknown tiles stay on the native sprite material (the lab
returns null for 255), so they are not tinted; that itself identifies them as
native loose land.

### Material mapping (first proof)

| land class | shader id | procedural surface |
|---|---:|---|
| grass | 0 | grass |
| dirt | 1 | dirt |
| sand | 2 | sand |
| stone | 3 | cobblestone |
| forest | 0 | grass |
| moss | 0 | grass |
| snow | 5 | rock |
| water | 255 | native art (hued/light) |
| unknown / transition | 0..5 or 255 | TexID/name/colour fallback; unresolved void stays native |

255 is the native sentinel. The native texture's RGB and alpha are sampled as
before; outside the diamond the alpha stays 0.

`world_scale = 1.5` metres per tile: one 44 px UO land tile is about 1.5 m, or
0.034 m/px, the same density as the old pixel-space domain. The mesh pattern is
anchored to `CUSTOM1.zw` tile space, so it follows the quad's UV/projection
rather than swimming flat over the screen. Loose sprites keep the old
`sprite_world_scale = 0.034` pixel-space domain.

Hue, light, brightlight, circle-of-transparency and water uniforms stay on the
batcher's mesh material and reach it through `SetOnAllMaterials`; the lab only
adds its own procedural uniforms. Loose per-class materials are separate and
receive the lab tuning through `SetOnLabMaterials`.

## Grid probe

The original material grid probe still works unchanged apart from the include:

```text
tools\godot\godot-console.cmd --headless --path godot/GUO --quit-after 120 res://src/Labs/ProceduralTerrain/ProceduralTerrainProbe.tscn
```

Expected output ends with:

```text
[procedural-land] PASS off-state, shader load, classifier, CUSTOM0.w/CUSTOM1, shared mesh material hook, loose materials, debug, scale, lighting, tuning, merged flags
...
[procedural-terrain] PASS path=D:\repos\GodotUO\build\procedural_terrain_probe.png size=1024x768 mean=... stddev=... colours=...
```

The default grid output is `<repo>/build/procedural_terrain_probe.png`; set
`GUO_PROCEDURAL_TERRAIN_PROBE` to an absolute path to write somewhere else.

The headless start runs the lab checks first (off state, shader load,
classifier ids, the stretched id bit, a synthetic `MeshLayer` whose `CUSTOM0.w`
and `CUSTOM1` are read back, a real batcher mesh-material adoption with
`LandMaterial` still null, the original shader restored on off, loose-material
creation, debug, scale, lighting, merged flags, and every live tuning command
with its main/loose uniform). It then re-executes the scene with the mobile
renderer for the grid PNG, because Godot's `--headless` display driver cannot
rasterize.

## Mesh proof

A second probe draws four synthetic land quads through the real `MeshLayer`
writer and `UltimaBatcher2D`, under `procedural_land.gdshader`:

```text
tools\godot\godot-console.cmd --headless --path godot/GUO --quit-after 180 res://src/Labs/ProceduralTerrain/ProceduralLandMeshProbe.tscn
```

It writes `<repo>/build/procedural_land_mesh_probe.png`
(`GUO_PROCEDURAL_LAND_MESH_PROBE` overrides the path), verifies that the
diamond corners are transparent, that every centre is drawn and that the four
material means differ, then prints:

```text
[procedural-land-mesh] PASS path=... corners=clear centres=drawn min_rgb_distance=...
```

Last run: grass `rgb=(0.101,0.147,0.050)`, dirt `rgb=(0.169,0.143,0.101)`,
sand `rgb=(0.320,0.314,0.263)`, cobblestone `rgb=(0.177,0.189,0.190)`,
minimum pairwise RGB distance 0.123.

## 44 px readability probe

A third probe draws the real 44x44 diamond at 1:1 and under a 4x camera
transform, for each of grass, dirt, sand and cobblestone, through the loose
flat path (`forced_material`, no CUSTOM0):

```text
tools\godot\godot-console.cmd --headless --path godot/GUO --quit-after 200 res://src/Labs/ProceduralTerrain/ProceduralLand44Probe.tscn
```

It writes `<repo>/build/procedural_land_44px.png`
(`GUO_PROCEDURAL_LAND_44_PROBE` overrides the path) and prints:

```text
[procedural-land-44] PASS path=... corners=clear centres=drawn min_rgb_distance=...
```

Last run at the default loose-sprite scale `sprite_world_scale = 0.034`: 1:1 means grass
`(0.101,0.144,0.050)`, dirt `(0.124,0.101,0.069)`, sand
`(0.332,0.325,0.272)`, cobblestone `(0.162,0.174,0.176)`; the 4x column uses a
different world patch, so its means are not expected to match exactly (dirt is
lighter there). The 1:1 tile reads as a material swatch with visible texture,
but dirt and cobble are dark and sand is subtle; the 4x view resolves the
detail. The default is kept: the 1:1 image does not justify a different scale,
and the earlier in-game screenshot at 0.034 looked acceptable.

## Tuning sheet probe

A tuning sheet draws the four land clusters (grass, dirt, sand, cobblestone)
at 1:1 and 4x for every combination of `world_scale` 0.8/1.5/2.4 and
`exposure` 0.8/1.2/1.6:

```text
tools\godot\godot-console.cmd --headless --path godot/GUO --quit-after 400 res://src/Labs/ProceduralTerrain/ProceduralLandPbrProbe.tscn
```

It writes `<repo>/build/procedural_land_tuning.png`
(`GUO_PROCEDURAL_LAND_TUNING_PROBE` overrides the path) and PASSes when the
grid is non-blank and the grass luma rises with exposure on every row. Last
run: scale 0.8 luma `0.084/0.124/0.165`, scale 1.5 `0.104/0.156/0.206`,
scale 2.4 `0.070/0.104/0.139` for exposure 0.8/1.2/1.6.

The same probe also writes the PBR sheet (below). On a headless launch it
re-executes itself once with the mobile renderer, because the headless display
driver cannot rasterize a SubViewport.

## PBR sheet probe

The PBR sheet draws all six materials (grass, dirt, sand, cobblestone, farm,
rock) at 1:1 and 4x, five rock debug views (normal, height, AO, roughness,
specular), and a tilted rock normal with `game_light_mix` 0 and 1:

```text
tools\godot\godot-console.cmd --headless --path godot/GUO --quit-after 400 res://src/Labs/ProceduralTerrain/ProceduralLandPbrProbe.tscn
```

It writes `<repo>/build/procedural_land_pbr.png`
(`GUO_PROCEDURAL_LAND_PBR_PROBE` overrides the path) and PASSes when every
material is drawn and distinct, the debug views are non-blank, the normal view
is blue-dominant, the tilted normal is red-dominant, and the game-light mix
changes the tilted sample. Last run: grass `(0.129,0.188,0.063)`, dirt
`(0.125,0.098,0.067)`, sand `(0.318,0.310,0.255)`, cobblestone
`(0.161,0.173,0.176)`, farm `(0.071,0.055,0.035)`, rock `(0.267,0.298,0.290)`
at 1:1; the tilted game-light sample is `(0.106,0.133,0.137)` at mix 0 and
`(0.078,0.098,0.102)` at mix 1.

## Lighting-response probe

The lighting probe draws the same rock quad at `sun_moon_brightness`
0/1/2 (rows) and `classic_light` 0.5/1.0/1.5 (columns). A bottom row uses a
tilted rock normal to prove the dynamic `light_direction`: default,
azimuth/altitude 45/35, and 225/35:

```text
tools\godot\godot-console.cmd --headless --path godot/GUO --quit-after 400 res://src/Labs/ProceduralTerrain/ProceduralLandLightingProbe.tscn
```

It writes `<repo>/build/procedural_land_lighting.png`
(`GUO_PROCEDURAL_LAND_LIGHTING_PROBE` overrides the path) and PASSes when mean
luminance rises monotonically with the sun slider, the classic columns rise on
the nonzero sun rows (at 0% both are 0, so only the pedestal remains), and the
tilted normal shades differently for the opposite sun angles. Last run:

```text
sunmoon 0.0  classic 0.5=0.008 1.0=0.008 1.5=0.008
sunmoon 1.0  classic 0.5=0.213 1.0=0.312 1.5=0.410
sunmoon 2.0  classic 0.5=0.412 1.0=0.607 1.5=0.799
sun direction default=0.348 45/35=0.348 225/35=0.179
```

The lab probe also sets `sun_moon_brightness`, `classic_light` and a pinned
sun angle through the live path and reads them back from the main and a loose
material, so the Pump wiring is covered without a shard.

## Light-pass probe

The light-pass probe draws the same rock quad twice through the lab's borrowed
mesh material, then draws a white radial sprite with `BlendState.Additive` over
the right quad only:

```text
tools\godot\godot-console.cmd --headless --path godot/GUO --quit-after 400 res://src/Labs/ProceduralTerrain/ProceduralLandLightPassProbe.tscn
```

It writes `<repo>/build/procedural_land_lightpass.png`
(`GUO_PROCEDURAL_LAND_LIGHTPASS_PROBE` overrides the path) and PASSes when the
lit quad's mean luminance is at least 0.02 brighter. Last run:
land only `0.177`, land + additive light `0.266`, delta `+0.089`.

This proves the item-order fix: the land stays on the batcher's existing mesh
material item, so an additive lamp/cursor light drawn afterwards brightens it.
Statics are handled by the static-floor probe next.

## Static floor light probe

The static-floor probe uses the real `RealtimeLightTarget`, not an additive
overlay. It draws a dark 44x44 flat floor static twice into a world target,
builds a synthetic `RealtimeLightField` with one small lamp, adds only the lit
floor tile to the light target (the unlit tile stays in the target's ambient
clear), and multiplies the world by the target using the same zero/source-colour
equation as `GameScene._darknessBlend`:

```text
tools\godot\godot-console.cmd --headless --path godot/GUO --quit-after 500 res://src/Labs/ProceduralTerrain/ProceduralLandStaticFloorLightProbe.tscn
```

It writes `<repo>/build/procedural_land_static_floor_light.png`
(`GUO_PROCEDURAL_LAND_STATIC_FLOOR_PROBE` overrides the path) and prints:

```text
floor_unlit=0.018 floor_lit=0.280 delta=+0.262 retained=all-visible
```

PASS requires the lit floor to be brighter than the unlit one. Production
retains every visible flat ground static regardless of light reach (ADR-0039's
retained, light-independent geometry; the field shader decides the light), so
this probe no longer asserts the old lit/unlit candidate rule. It still adds
only the lit tile so the multiply difference is visible.

## Slope probe

The slope probe draws grass, dirt, sand and cobblestone through the real
`MeshLayer` path twice, once with the flat `(0,0,1)` terrain normal and once
with a strongly light-facing tilted normal. A third row draws the height debug
view for the same grass tile in both orientations:

```text
tools\godot\godot-console.cmd --headless --path godot/GUO --quit-after 400 res://src/Labs/ProceduralTerrain/ProceduralLandSlopeProbe.tscn
```

It writes `<repo>/build/procedural_land_slope.png`
(`GUO_PROCEDURAL_LAND_SLOPE_PROBE` overrides the path) and PASSes when every
cell is drawn, every tilted material changes luma by more than 0.004, and the
flat/slope height views are identical. Last run: grass `+0.023`, dirt `+0.023`,
sand `+0.051`, cobblestone `+0.043`; height delta `0.0000`. The identical
height views show the slope normal only changes shading, not the tile-space
pattern.

## Material grid

UV is split into `material_grid` cells (3x2 by default), row-major:

| id | material | detail |
|---:|---|---|
| 0 | grass | clump Voronoi, broad blade strokes, moss/thatch, clover and tiny flowers |
| 1 | dirt | clod ridges, granular fbm, sparse pebbles, straw, damp patches |
| 2 | sand | warped wind ripples, fine grain, shell specks, wet sheen and glints |
| 3 | cobblestone | warped Voronoi F1/F2, mortar joints, bevels, stone colour variation, moss |
| 4 | farm rows | curved anisotropic furrows, clod relief, crop canopy and leaf clumps |
| 5 | rock | warped fracture plates, fissures, rough grain, iron stains, lichen, moss in joints |

Each grid cell maps its local UV into metres:

```text
grid mode:   world = (cell + fract(uv * material_grid)) * world_scale + world_offset
single mode: world = uv * world_scale + world_offset
```

The grid probe uses `world_scale = 1.6` (a 1.6 m ground swatch per cell). All
internal frequencies are cycles per metre. The land shader instead uses
`p = CUSTOM1.zw * world_scale` on meshes (`world_scale` is metres per tile) and
`p = world_px * sprite_world_scale` on loose flat sprites (metres per pixel).

## Shader uniforms

| uniform | type | purpose |
|---|---|---|
| `material_grid` | vec2 | grid dimensions; 3x2 in the probe (grid shader only) |
| `single_material` | int | `-1` = grid mode, `0..5` = one material (grid shader only) |
| `world_scale` | float | metres per grid cell (probe) or metres per land tile (mesh) |
| `sprite_world_scale` | float | metres per canvas pixel for loose flat sprites |
| `tile_space` | bool | use CUSTOM1.zw tile space (meshes) vs world_px (sprites) |
| `world_offset` | vec2 | world anchor; keeps patterns stable as chunks move |
| `forced_material` | int | loose flat land: force this class id instead of CUSTOM0.w |
| `forced_stretched` | bool | loose flat land: false; used with `forced_material` |
| `debug_materials` | bool | flat red, stretched blue, native magenta tint |
| `light_direction` | vec3 | tangent/world direction towards the sun |
| `light_color` | vec3 | direct light tint |
| `light_energy` | float | direct light strength |
| `sky_color` | vec3 | hemisphere sky ambient |
| `ground_color` | vec3 | hemisphere ground bounce |
| `normal_strength` | float | height-to-normal scale |
| `exposure` | float | final exposure before output |
| `moisture_bias` | float | shifts the wet/dark patch mask |
| `detail` | float | scales the highest-frequency grain (LOD hook) |
| `roughness_scale` | float | PBR roughness multiplier |
| `specular_scale` | float | specular/f0 multiplier |
| `height_strength` | float | detail-normal and cavity AO strength |
| `game_light_mix` | float | blend the `get_light()`-only game sample (0..1) |
| `sun_moon_brightness` | float | UO+ sun/moon slider (0..2); scales direct and ambient; 0 is true 0 |
| `classic_light` | float | ClassicUO custom light level (0.0625..1); scales ambient only |
| `debug_view` | int | `0` shaded; `1` normal, `2` height, `3` AO, `4` roughness, `5` specular |

`surface_at()` and `shade_surface()` are the integration surface; a spatial
wrapper supplies world XZ and a real normal. `shade_surface()` is compact
Cook-Torrance for a top-down ground plane, not a general BRDF: `V` is straight
up, `metallic` is 0 for these materials, and there is no shadow, fog or
environment reflection.

## Known limits

- Transitions only soften the edge band; material ids are still per diamond.
  There is no multi-tile material splat and no cross-tile blend beyond the two
  strongest neighbours plus the current material.
- Transition fallback is heuristic. It maps 195 of 196 known transition ranges
  on this install; the one remaining is water by TexID/name/colour and stays
  native. Warm custom roads are ground; exact water still stays native.
  Water always stays native, and a transition name containing water is treated
  as water (conservative). The audit's `native void` and example ids show what
  still falls through.
- The classification is baked at chunk build. A chunk built before this
  classifier keeps its old id until rebuilt; restart or relog after changing
  the classifier, or force the affected chunks dirty.
- Loose flat per-class materials are separate canvas items; they may still draw
  over the additive light pass. The main chunk land now uses the batcher mesh
  material and receives lamps/cursor light. Loose-land item order is a follow-up.
- A 3x3 diagonal corner can see a slightly different second neighbour on each
  side, the diagonal-corner limit. Loose flat land, statics and Depth World
  remain hard/native. Merged land is forced off while the lab is on and carries
  255 neighbours as a safety.
- Static art is untouched. The big cobblestone courtyard at 1433,1701 is
  static/deprecated art, not land; only `Land` objects get a material id.
  Ground statics are a later decision.
- No Depth World yet. RD draws land from resident buffers and never reaches the
  canvas material; the port to that backend is later work. `--merged-land`
  (`DrawLandMesh`), merged cover and `--gpu-world` take other seams and are not
  covered. Loose flat land also stays native in RD/ordered replay.
- Farm override pending. Material 4 (farm rows) exists in the block and is
  shown in the PBR sheet, but no land class selects it yet; a debug override
  can be added after the first proof.
- Forest and moss read as grass, snow as rock in this first mapping.
- Tile shape, UVs and alpha are untouched. A stretched tile still uses its
  texmap UV and full-rect alpha; the procedural pattern is evaluated in land
  map pixels, not texmap space.
- Lighting is synthetic. `shade_surface()` uses its own sun and hemisphere
  ambient; `sun_moon_brightness` scales both, so 0% is true 0 (only the small
  albedo pedestal remains). This is lab land only. The canvas classic and
  classic-realtime light targets also scale their ambient by the same slider;
  additive lamps are independent. `classic_light` scales the lab ambient, and
  `game_light_mix` can add the client's light-only `get_light()` sample. The
  full day/night target is not readable per material. Shadows, fog, seasons,
  picking and water are the renderer's, not this lab's.
- Static art does not run the procedural shader. The cave floor therefore
  ignores the PBR sun/classic sliders, but realtime lamps and the cursor light
  do light flat floor statics through `RealtimeLightTarget` (see the
  static-floor probe). Only tiles inside a light's reach pay for the static
  light sprite; outside reach the target's ambient clear still applies.
- PBR is compact, not physical. `metallic` is 0, `V` is straight up, there is no
  environment reflection, and `roughness_scale`/`specular_scale` are live
  multipliers. Parallax is intentionally absent (no height texture or depth
  prepass; it would break shared-edge warping and atlas alpha); height still
  drives normals and cavity AO.
- No texture cache, material LOD or streaming. `fwidth` fades high frequencies
  at distance, and `detail` is a manual LOD hook.
- The probes are windowed GPU captures under a headless launcher. A machine
  with no desktop/GPU can build and load them but cannot capture a PNG.
- No exported client, no profile field, no persistence, no generated textures,
  and no Tessa model or sidecar. The old `src/Labs/TerrainVariants/` lab is
  independent and stays off.
