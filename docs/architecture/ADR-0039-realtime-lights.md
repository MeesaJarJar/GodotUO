# ADR-0039: Realtime Lights, a tile-grid light field for the 2D world

Status: Drawing path retired 2026-11-14 (owner decision; see the amendment at the end). Originally Proposed, 2026-10-19 (the owner chose the direction in the lighting
seat's window; the HD lighting draft, PR 57, stays a draft and is not built on).

## Context

Classic UO lighting is a screen-space overlay: the light target is cleared to
one grey (the shard's light level) and `light.mul` sprites are added on top,
then the world is multiplied by that target (`GameScene.PrepareLightsRendering`,
`RenderTargets.Draw`). Light passes through walls, a room next to a torch is
as bright as the one holding it, and the world is lit only when the shard
says it is dark.

The HD lighting draft stacked screen-space passes on that overlay: a sun
march over a height buffer driven by a manual clock, a 24-tap radiance
average, a luma Sobel "normal" and an ACES tonemap. Reviewed in the engine,
the manual sun fought the shard's light level (a noon scene stayed black),
the square occluders cut hard bites out of the light sprites, the radiance
term bled through walls and the Sobel lit pixel-art edges on the wrong side.
Those faults are structural: the art is pre-shaded with a fixed light
direction, and the shard owns the clock.

## Decision

An L1 client option, **Realtime lights**, off by default. It is built into the
client (no pack); it follows ADR-0027's amendment for how an L1 render option
plugs in (profile field, both Options interfaces, off-state untouched) and
ADR-0023's rules (stateless, nearest, the world draw unchanged).

1. **Light is a field on the tile grid, not a sprite on the screen.** Each
   frame the scene collects the same light offers the classic loop collects
   (`AddLight`), extended with the source's tile X, Y, Z. For each light the
   CPU computes a small map of the tiles it reaches (radius from the
   `light.mul` sprite size) by stepping a line through a blocker grid built
   from tiledata: walls, and impassable statics taller than a step, block;
   doors, windows and the light's own tile do not. A blurred 3x3 softens the
   edges. The per-light map is cached and recomputed only when the light or
   the blockers around it change. The sum of ambient plus every light is the
   light field. The sum has no ceiling; a cell brighter than white is
   scaled by its brightest channel when read, so a torch's orange stays
   orange at the flame instead of clipping channel by channel to yellow.
2. **The shard owns the clock.** Ambient comes from the light level the shard
   sends (0x4F / 0x4E, through `IsometricLight`), mapped through a colour
   ramp: full daylight at level 0, warm at dusk, blue-grey at 30. The
   existing Options **Light level** override is the override slider. Tiles
   under a roof get a lower daylight ambient, so interiors read as indoors.
3. **The field is drawn into the light target as geometry.** Land tiles are
   drawn as their own iso quads with one light colour per corner (the Diablo
   II method), so the ground shades smoothly without a texture lookup. Tall
   statics are drawn again, masked by their own sprite alpha, in the flat
   colour of their tile, so a wall takes its tile's light rather than the
   ground behind it on screen. Flat ground statics (cave and interior floors,
   carpets, paving) are also drawn, but only on tiles inside a light's reach:
   there is no lit land under them in a cave, so they sample the field at their
   base plane. Upper floors remain cover and keep their own ambient. Everything
   draws through one canvas item into a GUO-owned target the size of the light
   target; `RenderTargets.Draw` blends it exactly where it blends the classic
   light target, with the classic darkness blend. The world draw itself is not
   touched.
4. **No sun shadows, no tonemap, no normals.** The art's baked shading is the
   light direction. Time of day is colour only.
5. The option is active in daylight too: with level 0 the field is white
   outdoors and the result is the classic frame; indoors it is the roof dim.
   With the option off the classic path runs byte for byte as before: the
   extra target is never built.

## Consequences

- Cost: a grid of about 65x65 cells per frame, one line walk per light per
  cell inside its radius (cached), one triangle array for the visible land
  and one masked quad per visible tall static into a second small target.
  No shadow maps, no extra passes, no HDR. Measured numbers go with the PR.
- The masked static redraw is a second draw of the visible tall statics into
  the light target; the perf lane's draw-call budget is told.
- `AddLight` gains one guarded line (the realtime hook) and
  `PrepareLightsRendering` / `InitializeRenderTargets` one each (the mode
  gate); `RenderTargets.Draw` reads an override texture. All marked.
- A light held by a mobile moves every frame. Visibility is cached on the
  tile grid at 1/8-tile source offsets, so a pooled source crossing a wall
  edge updates its occlusion without a full-tile snap; falloff still uses the
  sprite's interpolated sub-tile position every frame. The screen-space target
  is reused only while the view matrix, sources, world version and grid are
  unchanged; a camera/source/world change redraws it the same frame, while
  ambient-only changes may take the 100 ms throttle. (Superseded by the
  2026-11-27 amendment: geometry is retained and world-anchored, and only a
  structural change rebuilds it.)
- A moving spell offers its own position and light graphic, including after
  its source becomes coordinates; the classic source-entity offer remains
  unchanged when the option is off.

Owner review follow-up (2026-10-19, director relay): pools must remain distinct
around their carriers rather than washing the whole plaza orange. Radius uses
the light sprite's width (`width / 44` tiles), with energy 2.2, accounting for
the effective footprint after corner averaging and falloff.
The ambient colour ramp is normalized to the classic grey's luminance, keeping
the same night level equally dark in the ON/OFF comparison. Untinted lamps use
a warm flame tint. These adjustments affect only the enabled option.

Amendment (2026-10-20, lighting lane): the option gains three inputs, none
of which changes the frame unless used. A light profile file (item graphic
and light id to radius, tint, energy and one of five falloff curves A..E or
a sampled custom curve) is read from the workspace; missing or broken, the
built-in default overrides nothing. A spell-effect hook
(`RealtimeLightEffects.Add`) adds a temporary coloured light at a tile for a
duration; it joins the sources after the light offers. A per-frame cost log
and an ASCII dump of the grid (with a pixel-to-tile readout) are behind
environment variables. Curves and energy act in the per-frame accumulation,
not the cached visibility. Classic lighting reads none of it. The file format
is data_formats section 45; a Store pack kind for profiles is later work.

Amendment (2026-10-21, owner review of the lighting stills: "the walls
aren't lit properly and they stand out"): decision 1 and 3 are refined.
Walls are lines on their tile, read from the art's silhouette (a wall along
X shows its +Y face, one along Y its +X face, a corner both), not whole
blocked tiles; light stops at a line from either side, so each face takes
only its own side's light and a building or a post throws a shadow behind it.
The field is sampled four times per tile side and drawn per pixel: the
samples ride in as a texture, land corners and sprite corners carry their
world point, and a wall's columns read the field just in front of their face,
so a face toward a torch brightens and falls off with the same curve as the
ground beside it, and a window matches its wall. A lamp on a wall's tile
shines from in front of the shown face. The tile-colour Gouraud land and the
flat per-tile sprite tint are gone. Measured on the editor's oversized World
view (160 x 152 tiles, 19 lights), the light pass costs about 7 ms a frame
against about 3 ms before; the extra time is the field texture and the sample
grid.

## Validation

UO+ spell-light amendment (2026-10-20, owner-authorized night-push brief):
`SpellLighting` is a separate L1 non-parity option, off by default and requiring
Realtime lights. A marked hook after effect construction emits a short source
burst for known fire/energy projectiles and a recipient burst for heal-style
effects or lightning. A marked arrival hook reads the current target and emits
an impact burst, including projectiles without a classic explosion sprite.
No effect animation, packet or draw order changes. Bursts are stationary, not
projectile trails. Shards reuse effect graphics, so mappings describe graphics
rather than identifying spell IDs. Details and curated values are in section 45.

The temporary hook distinguishes spell bursts for cleanup and caps them at 16
live. World offers have priority; temporary collection uses only spare slots
within the existing classic 100-light cap. This replaces the prior additional
64-source allowance, retaining the hook table's 64-entry storage limit. The
existing per-frame budget log counts admitted temporary sources. Disabling
either option, changing map or logging out removes spell bursts. Classic light
offers, art filtering and the off-state target remain unchanged.

`client.spell.lighting` runs `SpellLightingProbe.tscn` headless: real creation and
arrival seams, resolved tile positions and field colour, default-off persistence,
parent gate, fade/expiry, saturation and cleanup. The probe invokes arrival
synthetically and does not claim a live projectile or screenshot review.

Spell-wall integration proof (2026-10-21): the same resolved arrival source
is checked against a two-sided wall edge. Its near face is lit, intensity
falls off along that face, and the far face and cells behind it remain at
ambient. The spell-only gate and 100-source collection limit are unchanged.
The editor smoke's `spellwall` fixture provides matched native-art stills
with a stationary fire-impact source; see `tools/editor_smoke/README.md`.

`client.realtime.lights` runs `RealtimeLightsProbe.tscn` headless: default
off and persistence, the ambient ramp end points, a wall blocking a light
and a door not blocking it, falloff to zero at the radius, the cache hit and
its invalidation, the roof dim, and the retained target: the world-anchored
transform matches `view * (world - offset)`, a camera move updates the
transform without submitting geometry, an idle field upload does not rebuild,
and a structural change does rebuild. The smoke carries the same line.
Rendered proof (a torch-lit room by night, a tavern by day, the classic frame
with the option off) is evidence with the PR, not inferred from the probe.

## Retired drawing path, 2026-11-14 (owner decision)

The owner removed the old realtime lights **drawing path**. Reason: on a Steam
Deck at far zoom it cost 10-21 ms per frame (65 ms in the owner's recordings),
and lighting speed mode (ADR-0048/0049) replaces it.

Removed: the per-frame field and geometry rebuild (`GameScene.RealtimeLights`
draw code, `RealtimeLightTarget`), the field summation, `Cell`/`FineAt`/texture
encode and ASCII dump in `RealtimeLightField`, `RealtimeLightsDebug`
(`GUO_LIGHTS_BUDGET`, `GUO_LIGHTS_DUMP`), the **Classic realtime lights (CPU)**
Options checkbox, and the old probe's field assertions. Compatibility and canvas
players get classic lighting (speed mode already reports itself unavailable
there).

Kept, because speed mode uses it: light offers (`RealtimeLightField.Source`,
`GameScene.RecordRealtimeLight`), profiles and falloff curves
(`RealtimeLightProfiles`), the tile grid and reach rays (`ComputeReach`,
`SpeedReach`, `LightOrigin`), `RealtimeWallFaces`, `AmbientFor`, `RoofDaylight`,
`UpperFloorZ`, `NoBlock`, `RealtimeLightEffects` (spell bursts), `SpellLighting`,
`ProjectedShadowMaskRd` (speed mode's shadow masks) and `RealtimeAmbientLevel`.

`Profile.RealtimeLights` stays as a retired field so old saved profiles load;
nothing reads it (docs/data_formats.md section 45). `uoplus-max` now enables
lighting speed mode instead. `RealtimeLightsProbe` remains in the smoke and now
tests only the shared core. The sections above describe the retired design and
are kept as history.

## ADR Dependencies

- ADR-0001 (presenter seam): traversal, sorting and the world draw are untouched.
- ADR-0023 (post-processing): stateless, nearest, composited in the one place.
- ADR-0027 amendment (Enhanced HD): the L1 render-option plug-in shape.

## Engine Compatibility

Godot 4.7.2 mono. Uses `SubViewport`, `RenderingServer.CanvasItemAddTriangleArray`
and `CanvasItemAddTextureRectRegion` with a canvas-item shader; nothing 3D, no
`PointLight2D`, no HDR 2D. Works on the Compatibility renderer. The 2026-11-27
GPU field needs the global `RenderingDevice` (Forward+ or Mobile) and RGBA8
storage images; Compatibility, web, mobile and headless keep the CPU field.

## GDD Requirements Addressed

None registered; a client option under the feature-layer policy in AGENTS.md.

## Amendment 2026-11-22: the browser's lit path

The web export only has the Compatibility renderer, so ADR-0048's enhanced
(speed-mode) lighting cannot run there (`DepthWorldProbe.Enabled` is false and
`SpeedModeDebug.Supported` follows it). This field is the browser's lit path:
`RealtimeLights` is now a Web platform default (`PlatformDefaults` v13), and
the GUO lighting panel's controls drive it instead of being greyed out:

| Control | What it drives here |
|---|---|
| Light range | light radius multiplier |
| Light brightness / energy | source energy multiplier |
| Night floor | ambient floor: `max(floor, shard level)` |
| Ambient brightness | canvas target ambient multiplier (0..2, true 0 at 0%), also the SpeedMode/Depth World control; the procedural land lab uses it for its direct/ambient split |
| Soften | extra 3x3 blur passes (1..3) |
| Cursor light | `RealtimeLightEffects.SetCursor` (was speed-mode only) |

Still Depth-World-only: the pinned sun angle, normal maps, specular/gloss, AO,
light shafts, and the StructuralSun / PolarShadow compute passes. A browser
keeps lamp occlusion from the field and the shard's ambient colour, but not
directional sun shadows. Motes and mist are canvas-batched and are on by
default for the web (`AtmosphereEnabled`, `AtmoMoteDensity`).

## Amendment 2026-11-27: retained world-anchored geometry

Measured on the canvas at zoom 1.0: idle ~94.5 FPS (Draw 6.41 ms, the light
target redrawn only 328 of 10,098 frames), walking 56 FPS (frame 18.0 ms,
Draw 16.04 ms, the light target redrawn every frame). A target geometry
rebuild cost ~6.5 ms CPU draw plus ~1 ms grid plus the field. The cause was
structural: `DrawRealtimeGeometry` built the land and static quads in
camera-relative screen pixels (it subtracted `_offset`), so any camera move
required a full rebuild even though the `RenderTarget2D`'s SubViewport
(`UpdateMode.Always`) re-renders its retained canvas item every frame anyway.

Decision 3 is refined:

1. **The geometry is built once in world-anchored pixels and retained.** The
   canvas item's transform is set per frame to
   `T = view * Transform2D(identity, -offset)`, so a pixel maps as
   `screen = view * (world - offset)`, exactly the main world draw. A camera
   move calls `SetView` only: it sets the target's clear colour and the item
   transform, and submits no geometry.
2. **Rebuild only on a structural change.** `BeginGeometry` (clear the item
   and the vertex lists) .. `End` runs when the target is new or missing, the
   chunk-mesh content stamp changed, the 750 ms dynamic-static refresh fired
   (doors, dropped items) or zoom/target size changed. A camera move, a moved
   light or a lighting-only change no longer rebuilds. Walking mobiles are not
   a structural change: `Chunk.ObjectsVersion` bumps for every mobile step and
   rebuilt the grid most moving frames, so the grid hashes the land/static
   `ContentStamp` instead (the speed-mode grid's rule), with the slow force for
   dynamic statics. Culling keeps a 512 px retention margin around the target,
   so quads built at a chunk boundary still cover sub-chunk camera movement.
3. **The geometry is light-independent.** All visible land is included, as is
   every retained static that passes the allowed/Z/roof/cover/target-bounds
   filters; the old "inside a light's reach" land and sprite gates and the
   flat-ground-static lit check are gone. The field shader decides the actual
   light per pixel. Roof/cover flat vertices carry a white marker and scale
   the per-frame `roof_ambient` uniform instead of baking the build frame's
   roof ambient, so day/night still moves them.
4. **The field updates when its inputs change.** `Compute`, `FillTexture` and
   `SetField` run in the frame the sources (tile, radius, colour, energy,
   sub-tile offset), ambient/daylight/soften or blocker grid differ from the
   uploaded field. A changed field updates that same frame, so the cursor and
   moving-lamp shadow no longer wait for the old 100 ms redraw throttle; an
   unchanged field is reused exactly, so an idle frame pays no CPU field cost.
   Only the web/mobile path may throttle a changed field, and never across a
   geometry rebuild.
5. **The cost log is split** into `grid`, `field`, `geometry` and `view`
   values of the real intervals; the old `draw` entry double-counted the field.

The target stays screen-sized, so `LightOverride` and Glow are unchanged.
Nearest sampling and the light values are unchanged. One visible consequence
of the light-independent geometry: a receiver outside every light now samples
the field instead of being skipped, so at daylight it takes the field's
ambient (and, under a roof, the field's roof dim) rather than the flat clear
colour. At the measured profile (daylight 0) both are black, so the frame is
unchanged; the 750 ms refresh also bounds how long a moved light can change an
"above every light" classification. A pre-fix/after still comparison at
daylight is evidence with the PR.

Measured after (Windows, canvas, zoom 1.0, daylight 0, 2560x1369, saved spot
1423,1695, `GUO_LIGHTS_BUDGET=1`):
`bench_run.py lightretain-idle --extra=--canvas-world --warmup 15 --fps-seconds 8`
gave 120.4 FPS average / 129.7 median (min interval 96.5, max 153.2), frame
8.06 ms, Draw 5.73 ms; the per-frame light budget averaged grid 0.02 ms,
field 0.05 ms, geometry 0.04 ms, view 0.001 ms (geometry rebuilt 8 of 872
frames, the 750 ms force). Walking with Up held: 80.8 FPS (baseline 56),
field 4.1 ms, geometry 0.15 ms, 2.2% rebuild frames. Holding the middle mouse
and alternating the pointer (camera moving every frame, no walking): 129.1
FPS, median 131.0; frame 7.6 ms with `-profile`, Draw 5.79 ms, field 0.58 ms,
geometry 0.06 ms, 1.1% rebuild frames. The field compute itself is ~5-6 ms
when its sources change at this 144x144 grid (4 samples/tile); that cost was
already paid on every moving frame before this change and was folded into the
old budget's `draw` entry. The probe (`client.realtime.lights`) passes,
including the retained transform mapping, a camera move that submits no
geometry, and a structural change that rebuilds.

## Amendment 2026-11-27: GPU field compute

Measured with the retained geometry (above) at the saved spot, zoom 1.0,
daylight 0, 2560x1369: idle was 142.8 FPS, walking 74.2 FPS with the field at
4.5 ms, camera peek 121.5 FPS with the field at 0.59 ms. The walking cost was
`RealtimeLightField.Compute` plus `FillTexture` on the ~76% of frames where the
carried or cursor light moved sub-tile. The field sum and encode now run as a
compute pass on the desktop RenderingDevice; the exact CPU path stays as the
automatic fallback.

Decision 1, 3 and 4 are refined:

1. **The field has a CPU half and a GPU half.** `RealtimeLightField.Prepare`
   resolves ambient, roof share, the source list and each source's reach map
   (still cached by tile, Z, radius, soften and 1/8-tile offset; a hit costs no
   reach work). It deliberately does not sum or encode the fine samples.
   `Compute` remains the exact CPU path: `Prepare` followed by the same
   ambient fill and per-source accumulation as before. `Cell`, `FineAt`,
   `FillTexture` and the dump rebuild the CPU sum lazily from the prepared
   maps, so the gump readout and diagnostics keep their values without adding
   a per-frame CPU sum.
2. **One compute dispatch per changed field, on the render thread.** The scene
   submits the prepared frame; `RealtimeLightFieldGpu` packs it and dispatches
   at `RenderingServer.FramePreDraw`, before the light target's canvas is
   rasterised. The output is the same `FineWidth x FineHeight` RGBA8 texture,
   north row first, each channel `sqrt(v / 8)`: the target samples it with the
   existing decode (`c * c * 8`) and the same linear field filter. The
   geometry transform stays same-frame; there is no field lag. An idle frame
   (unchanged sources, ambient/daylight/soften or grid) submits and dispatches
   nothing.
3. **Inputs are packed, not per-source draws.** A 64-byte source record carries
   tile X/Y/Z, radius, raw sub-tile offsets, the resolved wall-lamp origin,
   colour, energy, reach side, curve id and the custom-curve offset/length.
   Ambient/roof/grid/fine sizes are one 64-byte record; roof flags are a
   per-tile `uint` buffer. Reach maps are floats in one storage buffer with a
   per-frame stride of this frame's largest side (never a fixed
   `MaxRadius` stride); each map is uploaded only when its globally unique
   revision changes. The dispatch writes an RGBA8 storage image.
4. **Curves are the shipped ones.** A..E use the same expressions as
   `RealtimeLightProfiles.Evaluate`; custom curves are a float storage buffer
   sampled linearly over `t = distance / radius`, exactly as the CPU does. The
   encode reproduces the CPU's 1/8192 table step and rounding. If a curve
   cannot be represented, or the device lacks RGBA8 storage images, the frame
   stays on the CPU field rather than changing the look.
5. **The fallback is automatic and exact.** No global RenderingDevice
   (Compatibility, headless), no RGBA8 storage/sampling support, a shader or
   buffer failure, or a field over the 64 MB reach cap keeps the current
   `Compute` + `FillTexture` path. A GPU failure is logged once and the next
   frame rebinds the CPU texture; the target never samples an uninitialised or
   freed texture. Web and mobile keep the CPU path. `GUO_LIGHTS_FIELD=cpu` is
   a diagnostic A/B override, not a user option.
6. **Budget.** `GUO_LIGHTS_BUDGET=1` gains `upload` (game-thread pack/copy) and
   `gpu` (the render-thread compute-list dispatch cost of the last submitted
   frame; GPU time itself is not observable). On the GPU path `field` is the
   CPU prep plus the bind, and should stay under 1 ms while walking.

Measured after, same spot/profile:
`bench_run.py gpu-field-idle --extra=--canvas-world --warmup 15 --fps-seconds 8`
gave 139.6 FPS with the per-frame budget logging on the final run (baseline
142.8; 164.5 without it; 143-179 across runs), field average 0.006 ms and
0.000 ms on an idle interval; `lightretain_move.py` walking gave 126.1 FPS
(was 74.2), field 0.158 ms, and the camera peek 130.4 FPS (was 121.5), field
0.016 ms. The GPU fixture in `RealtimeLightsProbe` compares the
GPU and CPU RGBA8 fields for a walled, two-curve, sub-tile-offset field: max
channel difference 0, and the null-device case is required to fail closed to
the CPU path. Daylight 0 and 100 stills with `GUO_LIGHTS_FIELD=cpu` and with
the GPU path are evidence with the PR: at daylight 0 the two frames differ by
a mean 0.05/255 with 0.11% of pixels over a 4-level channel difference
(moving mobiles and chat text), and at daylight 100 by a mean 0.98 with 0.47%
over 4 (more mobiles in view); the field regions themselves match. Compatibility
still runs the CPU field (its smoke took the
`compute=cpu (web/mobile or no RenderingDevice)` line).

## Amendment 2026-11-30: reach-cache aging and the build commit point

Two presentation defects came out of the sub-tile reach key (2026-11-27):

1. **The reach cache only had a whole-cache clear.** `RealtimeLightField.Prepare`
   (canvas) and `BeginSpeedReach` (ADR-0048, the desktop path) each did
   `if (cache.Count > 512) cache.Clear()`. With the 1/8-tile offset in the
   cache key, the cursor light (on by default) or a carried lamp leaves a new
   key every 1/8 tile, so the 512 cap was reached periodically and the clear
   made every stationary lamp recompute its reach map in the same frame: ~12
   maps at 2-3 ms each, the reported 30-40 ms hitch, plus a burst of reach
   texture re-uploads in the RD light pass. The cache now ages: an entry asked
   for this frame keeps its map, and the least recently seen keys are evicted
   first (down to a low-water mark), in both caches. The live set is bounded by
   the source count, so stationary lamps never recompute in a burst.
2. **`BeginGeometry` cleared the presented canvas item before the new build
   existed.** A rebuild that threw, or was abandoned, left the single light
   target cleared (ambient only) and `_rtDrawn` true, so the frame's catch
   dropped to classic lighting and the target stayed empty until the next
   structural rebuild. The item is now cleared in `End()`, the commit point;
   the previous complete build stays presented until then, and the catch keeps
   publishing it (`_rtFieldValid = false` retries the inputs next frame)
   instead of blanking the texture.

`GUO_LIGHTS_SWAPS=1` logs when the presented light texture changes identity
more than once in three frames, with the inputs that changed; the probe gained
"sub-tile cache churn never recomputes the stationary lamps" and "an abandoned
rebuild commits nothing".

## Amendment 2026-11-30 (2): named light trace and a sticky shadow selection

A lamp flicker that survives the ±2.5% flicker term needs the frame itself to
name its cause. The client now writes a durable `[lighttrace]` trace to
`%APPDATA%/Godot/app_userdata/GUO/logs/godot.log` (on by default on desktop,
`GUO_LIGHTS_TRACE=0` off). It logs only changes, plus a one-second summary:
the presented light's owner (`None`/`Canvas`/`Speed`/`Other`) and texture id,
the source set (added/removed/replaced by tile/Z/radius), a source's energy,
the ambient level/daylight, the camera zoom/offset, the sun term, the lamp
shadow selection, the reach recompute count, the GPU/CPU field source, and a
counter for each. A still frame is all zeros with a steady `lights=`; a
non-zero counter names the oscillating input.

Two deterministic defects were removed with it:

1. **`LightOverride` had two writers.** `DrawSpeedLights` now claims it only
   when speed lights are the active mode (starting from null) and otherwise
   only removes the override it set last frame, so the canvas field (which runs
   first) keeps its texture. The RD path's `lit` (compose visibility) and the
   canvas path's retained target can no longer alternate ownership per frame.
2. **The source order followed the draw order.** The speed path's offers arrive
   in depth order, which changes when a mobile walks past; index-keyed inputs
   downstream (shadow rows, the structural offer, the window key) could then
   change with it. Both paths now sort sources by tile, Z, radius and curve, so
   a still scene has exactly the same indices every frame.

The polar/structural lamp selection (`PolarShadowGeometry.Select`) is now
sticky: last frame's winners keep a 2x squared-distance advantage, so two
lamps at nearly the same distance cannot trade the polar atlas rows and the one
structural depth offer every frame. The lamp that loses that place loses its
polar map and its structural certification for the frame, which is visible as
that lamp flickering. A clearly closer lamp still wins; the probe covers the
marginal swap, the sticky keep and the genuine takeover.

## Amendment 2026-11-30 (3): the pointer light was the two-position flicker

The live trace at the field spot showed the exact oscillation, at 11 sources
and a stationary camera:

```
[lighttrace] sources 11 -> 11 added=[1428,1712,0,r3] removed=[1462,1694,0,r3]
[lighttrace] shadows structural=7 polar=10 (was 6/10)
[lighttrace] sources 11 -> 11 added=[1462,1694,0,r3] removed=[1428,1712,0,r3]
```

There is **no 11-source cap**: `RtSourceCapacity`, `FrameLightCap` and
`AddLight`'s `_lightCount` are all `MAX_LIGHTS_DATA_INDEX_COUNT` (100), and the
sort runs after collection. Both alternating entries carry `r3` and even
coordinates, which is `RealtimeLightEffects.Collect`'s pointer light: it snaps
its tile to a 2-tile block (`(int)floor(f*0.5)*2`) and always uses radius 3.
So the 11-source set was stable and **one** source (the pointer light) changed
position frame to frame; the "structural 6<->7" line is that same insertion
shifting every index after it in the sorted list, not two lamps competing.

The pointer target is `SelectedObject.Object`, which `DrawWorld` rebuilds every
frame from what was drawn under the mouse. An animated sprite's alpha at that
pixel, or two objects at the same depth, makes the pick flip every frame, so
the single pointer light alternated between the player's block and a lamp's
block; the lamp it landed on gained and lost a pool every other frame. That is
the flicker the owner saw.

Fixes:

1. `RealtimeLightEffects.PickHysteresis`: a hovered target must be the pick for
   two consecutive frames before the cursor light moves to it. A one-frame flip
   (animated sprite, depth tie) cannot move it; a stable hover still does, after
   16-33 ms. The probe runs 100 frames of an alternating pick and requires zero
   moves, then requires a stable pick to take over.
2. The pointer light has a fixed `Source.Id` (`CursorSourceId`), and `Source`
   gained an `Id` (the offer's stable fade key: serial or tile) used as the
   final `RtSourceOrder` tie-break, so the frame's source order is total even
   for two offers at the same tile and radius. `SameRealtimeSources` compares it.
3. The shadow selection's sticky history is now **positions, not indices**:
   `PolarShadowGeometry.Select`'s `previous` is `ReadOnlySpan<N3>` of last
   frame's winning lamp positions, matched within 0.01 tiles, and equal
   relevance breaks ties by position. An insertion/removal in the sorted source
   list can no longer move the sticky bonus to a different lamp or make one
   structural offer flap between two equal lamps. The probe covers equal
   relevance with one slot (the previous lamp keeps it), a clearly closer lamp
   taking over, and both span orders resolving to the same lamp.

## Amendment 2026-11-30 (4): why the first pointer hysteresis did not hold

The live trace still showed the same two pointer positions alternating with
`sourceChurn=20` and `shadowChanges=20` per second. The first rule was:

```csharp
if (_rtCursorPick.Accept(CursorPickId(hovered))) _rtCursorHover = hovered;
// Accept(ulong id): if (id == _candidate) { if (_frames < 2) _frames++; return _frames >= 2; }
```

Two things were wrong with it, either of which lets an alternating pick win:

1. **The identity was derived, not the object.** `CursorPickId` returned the
   mobile serial for an `Entity` and a hash for a `Static`/`Multi`; a null pick
   returned `0`. Two different targets that map to the same value compare as
   one stable candidate, so `Accept` returned true on every frame and
   `_rtCursorHover` followed the raw pick. The rule now compares the **object
   reference** (`ReferenceEquals`), which cannot collide.
2. **The counter counted calls, not frames.** `_frames` advanced per `Accept`
   call. With two calls in one frame (any second writer, a double draw, a
   rebuild) the "two consecutive frames" became "two calls in one frame", so a
   pick that alternates per frame was accepted immediately, every frame. The
   rule now takes `Engine.GetProcessFrames()` explicitly and is idempotent
   inside a frame; the requirement is **three consecutive frames**.

The cursor light is also updated exactly once per frame now:
`UpdateRealtimeCursorLight` is called from `GameScene.Draw` after the world draw
and before both light paths, and both paths' cursor blocks were removed. Audit:
`TryRealtimeCursorPoint` has one call site, `SetCursor` one, `ClearCursor` one,
and nothing calls `PickHysteresis.Reset` at runtime; the state lives on the
scene and survives every frame.

The trace names the mechanism for the next run:
`[lighttrace] cursor pick raw=..(id) accepted=..(id) won=.. frame=..` (raw
alternating with a still accepted target is the rule working; the same `frame=`
twice is a double call), and the one-second `ids=[ID@x,y ...]` where the
pointer light's id is always `FFFFFFFE` — two alternating tiles with that id is
one light moving, two different ids are two lamps and the churn is in the offer
set instead.

Probe: 100 frames of an alternating raw pick leave the accepted target (the
player) still; a target stable for three frames moves it exactly once even with
two calls per frame; two different objects never compare equal.

## Amendment 2026-12-01: the speed-light target churned because the RD world never started

The live trace reported a new speed-light target RID every frame, `lit=False`,
~26 FPS and growing VRAM. The log's real line was:

```
[rd-world] canvas fallback: Ordered shader contract: unexpected optional capability
```

`OrderedWorldShaderContract` required the compiled SPIR-V to declare exactly one
`OpCapability` (`Shader`). The new world shader (parallax + normal pages) emits
an additional, benign capability, so `OrderedWorldDevice.InitializeRT` threw on
every attempt. `OrderedWorldCapture.RenderThread` reinitialises whenever the
world size differs from `_device.Size`, so each frame it disposed the device and
tried to compile again (26 FPS, allocation churn), the world stayed on the
canvas fallback, and no speed-light target was ever published: `lit` could not
be true and the "owner" token was whatever the unassigned wrapper reported.

Fixes:

1. **A capability only permits a feature; it does not change the binding ABI.**
   `Shader` is still required and every binding/offset/stride check still runs;
   any other capability is printed once (`[rd-world] ordered shader capability
   id=N (allowed; ...)`).
2. A failed device init is remembered for its size, so the shader is not
   recompiled and the pass is not reallocated every frame.
3. The trace's `lit` now uses `OrderedWorldCapture.LastFrameLit`, the render
   thread's verdict. It previously used `LastFrameOnPass`, which `Begin` resets
   during the same frame, so it always read false.
4. Change-only lifecycle notes name a target rebuild: `[lighttrace] device
   reinit WxH (was WxH)`, `speed light target create WxH`, `speed soften target
   create WxH`, `speed present target create WxH (was WxH)`,
   `speed presented rid=0x... soften=N`, `speed pass disposed (reason)`.

At rest after this: one `speed light target create`, one `speed present target
create`, a constant `speed presented rid=`, no `device reinit`, and the
one-second line reads `ownerSwaps=0` with `lit=True`.
