# Lighting — modes, options and debug

GUO has three lighting paths. **Classic** is the upstream default and the
fallback. **Classic realtime lights** and the **enhanced lighting speed mode**
are opt-in client options (L1), off by default.

This is the user and developer summary. The audit is
[lighting_inventory.md](lighting_inventory.md), the ordered plan is
[lighting_roadmap.md](lighting_roadmap.md), and the binding decisions are
[ADR-0039](architecture/ADR-0039-realtime-lights.md) (tile-grid light field),
[ADR-0048](architecture/ADR-0048-lighting-speed-mode.md) (GPU speed mode) and
[ADR-0049](architecture/ADR-0049-physical-lighting-world.md) (physical
structure and receivers).

## The three modes

| Mode | Replaces | Turn it on | Requires |
|---|---|---|---|
| Classic (default) | — | nothing | — |
| Classic realtime lights | the screen-space `light.mul` overlay, with a tile-grid field that walls block | chat `-lights`, or Options → GUO → Lighting and shadows → "Classic realtime lights (CPU)" | Compatibility renderer; nothing else |
| Enhanced (lighting speed mode) | the classic light target **and** the classic shadow image masks, with a per-pixel GPU light pass | Options → GUO → Lighting and shadows → "Lighting speed mode (GPU per-pixel lights)" | Depth World (ADR-0044) on Forward+/Mobile |

The two enhanced paths are not layered: while speed mode is on and supported,
it wins even if classic realtime is also ticked. The chat toggle makes this
explicit by clearing the other flag when it turns one on.

### 1. Classic (default)

The upstream path, unchanged. The light target is cleared to the shard's light
level grey, `light.mul` sprites are added on top, and the world is multiplied
by that target. One flat ambient value per frame; light passes through walls;
the classic shadow image masks are drawn as before. This is the parity
baseline and has no toggle.

### 2. Classic realtime lights (`-lights`)

Profile `realtime_lights`, default `false`. Replaces only the **light target**:
a CPU tile-grid light field (ADR-0039). Light offers are collected exactly as
the classic loop collects them, then a per-light reach map is cached and
invalidated on change. Tiledata walls block light; doors and windows do not.
Walls are treated as lines on their tile (art silhouette: along X, along Y, or
a corner), so each face takes only its own side's light. The field is sampled
four times per tile side and drawn per pixel into a GUO-owned target that
replaces the classic one at the existing seam.

- Ambient is the shard light level through a colour ramp (daylight → dusk →
  blue-grey at level 30); the shard owns the clock, and there is no
  player-facing time-of-day setting. Tiles under a roof get a roof dim.
- No sun shadows, no tonemap, no normals: the art's baked shading is the light
  direction. Spell bursts only add coloured lights (below).
- The world draw, ordering, picking, packet behaviour and the classic shadow
  masks are untouched.
- **Light profile file:** item graphic and light id map to radius,
  `radius_scale`, colour, energy and a falloff curve A–E or an explicit custom
  curve (33 samples). Read once at start from `GUO_LIGHT_PROFILES`, else
  `<workspace>/lights/light_profiles.json`; missing or broken means the
  built-in default and no change. Format: `data_formats.md` section 45.
- **Spell-effect lights** (`spell_lighting`, UO+ "Spell-effect lights" row with
  a density %) emit short coloured bursts. They are eligible only while a
  realtime path is active (classic realtime or a supported speed mode) and
  density is above zero.

### 3. Enhanced lighting speed mode

Profile `lighting_speed_mode`, default `false`. Replaces the classic light
target and the classic shadow image masks with a per-pixel GPU pass on the
Depth World (ADR-0048):

- a surface buffer (G-buffer) recording tile position, world Z, surface class
  (floor, wall faces, upright, roof, water) and flags (covered, wet, window,
  translucent), with its own depth;
- one additive screen quad per light, with falloff, facing, the cached tile
  visibility map, and lamp shadows (nearest N lamps get a polar shadow map);
- projected sun/moon silhouettes, one mask maximum, never stacked;
- window light by day, an edge-aware soften pass (labelled *approximate*),
  weather (rain, wetness, puddles, fog), wet-ground reflections, and the
  "lighting" water style binding the light target.

It needs the Depth World (ADR-0044) and a RenderingDevice: Forward+ or Mobile.
On Compatibility, or when the Depth World falls back to the canvas for a frame,
the option is **disabled with the reason shown** and the frame draws Classic.
ADR-0049's physical structure runs inside this mode; it does not add a fourth
mode.

## Profile fields

JSON keys are snake_case, as for every profile field. All are
`PORT DEVIATION (GUO)`.

| Field | Options label | Default | Options range | Scope |
|---|---|---|---|---|
| `realtime_lights` | Classic realtime lights (CPU) | `false` | on/off | Classic path |
| `spell_lighting` | Spell-effect lights (+ density %) | `false` | on/off (density 0–100) | Needs a realtime path |
| `lighting_speed_mode` | Lighting speed mode (GPU per-pixel lights) | `false` | on/off | Parent for the rows below |
| `speed_mode_night_floor` | Night floor (%) | `3` | 0–100 | Speed mode only |
| `speed_mode_soften` | Soften (approximate), steps | `3` | 0–10 | Speed mode only |
| `speed_mode_lamp_shadows` | Lamp shadows (lights) | `6` | 0–10 | Speed mode only |
| `speed_mode_sun_shadows` | Sun and moon shadows | `true` | on/off | Speed mode only |
| `speed_mode_window_light` | Window light by day | `true` | on/off | Speed mode only |
| `speed_mode_weather` | Rain, puddles and wet ground | `true` | on/off | Weather page, needs the parent |
| `speed_mode_reflections` | Reflections (approximate) | `true` | on/off | Weather page, needs the parent |
| `speed_mode_fog` | Weather fog | `true` | on/off | Weather page, needs the parent |
| `speed_mode_morning_haze` | Morning haze (%) | `0` | 0–100 | Weather page; also needs fog |
| `speed_mode_ambient_occlusion` | — (no control) | `false` | — | **Scaffold only; not implemented** |

Sub-options are inert unless their parent is on. The weather rows are disabled
until speed mode is switched on, and morning haze additionally needs fog. The
weather, reflection, fog and haze fields live on the **GUO: Weather and
ambience** panel; the rest on **GUO: Lighting and shadows**.

## Commands and diagnostics

| Command | Effect |
|---|---|
| `-lights` (chat) | Toggles `realtime_lights`. Turning it on also sets `lighting_speed_mode = false`; turning it off leaves the enhanced mode alone. Prints which classic state is active. |
| `-speedmode gbuf` (chat) | Toggles the surface-class debug view. The flag only has a visible effect while Lighting speed mode is on; other arguments print a one-line usage hint. Classes are painted red/green/blue/white with cover hatched. |
| `-sr4xstats` (chat) | Toggles the SuperRes 4x overlay. It reports SR queue/cache/generation counters and the `Anim:` mobile-animation SR counters. It is **not** a lighting stat. |

Environment variables, read at first use:

| Variable | Effect |
|---|---|
| `GUO_LIGHTS_BUDGET=1` | One line per frame with light count and per-stage cost in ms, plus a 60-frame average/worst summary. Classic realtime path. |
| `GUO_LIGHTS_DUMP=DIR[;FRAMES[;EVERY]]` | Writes the light grid as ASCII plus the pixel-to-world readout under the mouse and at the player: `DIR\lights_NNNNNN.txt` (defaults: every 30 frames, 10 files). |
| `GUO_LIGHT_PROFILES` | Path of the light profile file, instead of `<workspace>/lights/light_profiles.json`. |
| `GUO_SHADOW_MASK_DUMP=DIR` | Synchronous readback of the projected shadow mask targets. Diagnostic only; it stalls the device. |

## Off-state parity

Both enhanced modes are off on new and old profiles, and each off state is the
state before the feature existed:

- **Classic realtime off:** the classic light target runs and the extra target
  is never built (ADR-0039).
- **Speed mode off:** no surface buffer, light pass, shadow pass or pipeline is
  created (ADR-0048). Its acceptance is a **0 px capture diff and unchanged
  draw-call counts** against Classic, recorded per slice with the PR.
- **Speed mode unavailable:** the control is disabled with the reason text and
  the frame draws Classic; no attempt is made to half-run the pass.
- **Sub-options:** changing any of them while the parent is off changes no
  frame and creates no resource.

These are acceptance claims, not a proof by this page: the captures, draw-count
comparisons and resource-lifetime checks live with the slice evidence. See
`tools/scenarios/client/lighting_speed_shadows.md` and
`tools/scenarios/client/lighting_physical_world.md`.

## Not shipped

Be precise about these; none of them is implemented today:

- **Ambient occlusion.** `speed_mode_ambient_occlusion` exists in the profile
  (default off) but has no Options control, no probe and no pass that reads it.
  It is roadmap Step 2 in `docs/lighting_roadmap.md`, gated on ADR-0049's
  structural work. See `tools/scenarios/client/lighting_ao.md` for the
  acceptance contract.
- **Normal-map sampling.** `tools/normalmap_bake/` ships a Sobel v0 scaffold
  and the client seam exists (`ArtLoader` scans `Normals/Statics` and
  `Normals/Land` under the override root; `Art.TryGetNormal` and
  `Texmap.TryGetNormal` expose them), but **no shader consumes a normal map**.
  The G-buffer stores tile position, Z and class/flags, not art UVs, so the
  light pass cannot sample a per-sprite normal yet (roadmap Step 3). The bake
  command currently iterates statics only; land output is not wired.
- **Emitted-only ("no ambient") mode.** Roadmap Step 4; depends on AO.
- **Mobiles with per-frame normal maps.** Research-grade, deferred.
- **"Full replacement" of the classic paths.** The inventory's target, not a
  shipped state: both enhanced modes remain opt-in. Speed mode still needs the
  owner's decision before it becomes a recommended default (ADR-0048 status).

## Scenarios and further reading

- `tools/scenarios/client/lighting_speed.scenario.json` — surface transport and
  the rendered six-class fixture.
- `tools/scenarios/client/lighting_speed_shadows.md` — shadows, window light,
  clock, option persistence.
- `tools/scenarios/client/lighting_speed_weather.scenario.json` — weather and
  water in speed mode.
- `tools/scenarios/client/lighting_physical_world.md` — ADR-0049 physical
  structure (Debug fixture).
- `tools/scenarios/client/realtime_lights.scenario.json` — classic realtime
  lights.
- `tools/scenarios/client/lighting_normalmaps.md` and
  `tools/scenarios/client/lighting_ao.md` — contracts for the roadmap items.
- `docs/lighting/hd2d_review.md` — what the reviewed HD-2D client does, for
  comparison; nothing from it is copied into GUO.
