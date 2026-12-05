# ADR-0050 — Volumetric water surface

Status: proposed (owner-approved direction, implementation staged)

## Context

The client's water was a styled-tile renderer: `Render/Water/WaterRender.cs`
plus ripples, Store water styles, and a wet-land flag threaded through the chunk
meshes. It drew tiles as water quads with a wobble and per-style tint. That
system is being removed entirely (see "Removal") and replaced by one water
surface rendered as a GPU pass.

Two facts constrain the design:

1. **The renderer is 2D isometric.** There is no 3D scene to refract. What the
   client does have is a G-buffer: `surface_buffer` (world position, Z, surface
   kind, flags), a normal buffer, a depth buffer and the light pass, all produced
   by the Depth World / Speed Mode path (ADR-0044, ADR-0048).
2. **The owner wants water that is identical for every client.** Waves, tides and
   the seismic event must be a pure function of shard state, not of local time or
   a local RNG.

## Decision

Build one water surface as a **screen-space pass over the existing G-buffer**,
photoreal, and make it deterministic.

### Determinism

Every time-varying input is a function of the **shard clock** (`ShardClockState`,
the same source as the sun) and a **compile-time seed**:

- wave phase `t = shardMinuteOfDay * 60 + shardSeconds`
- spectrum seeded by a fixed constant, never `rand()` and never `Time.Ticks`
- tide and seismic state derived from the same clock plus shard-broadcast offsets

Two clients at the same shard time therefore compute the same surface. If the
shard ever broadcasts a tide/seismic offset, it overrides the local function.

### Simulation

Tessendorf FFT ocean on the GPU:

- 256×256 complex spectrum, Phillips initial spectrum, fixed wind direction and
  strength (wind may be modulated by the existing weather wind, which is already
  shard-driven)
- horizontal + vertical displacement IFFTs at half resolution
- normals from the slope spectra; foam from the Jacobian (compression) term
- rendered at half resolution and upsampled with a bilateral filter guided by
  depth, so the surface does not smear across silhouettes

### Surface

- Water plane at `WaterLevel` (UO Z), tile data from the map (`IsWet`), depth
  reconstructed from the G-buffer
- depth-based absorption (Beer–Lambert per channel), not a flat tint
- screen-space refraction: the already-rendered scene sampled with a normal
  offset, clamped near silhouettes
- foam where `abs(sceneDepth - waterZ)` is small: shoreline band, plus crest foam
  from the Jacobian
- sun specular and glints using the light pass's sun direction (including the
  new pinned angle) and ambient; lamp glints reuse the existing light offers

### Tides and seismic shoreline

- `WaterLevel = mean + amplitude * sin(2π * phase(shardTime))`, phase from the
  shard clock, period and amplitude profile-driven
- low/high tide therefore agree across clients and can be predicted
- **seismic event**: a decaying level offset plus a shoreline "run-out" band.
  Water drops quickly, foam races outward, exposed ground darkens and then dries
  over a configurable duration. Global amplitude and duration are shard state.

### Interaction

- foam and a ripple ring wherever the water plane meets land, statics, boats or
  pillars (depth difference in the G-buffer, no per-object CPU work)
- mobiles moving through water stamp wakes into the same ripple buffer

## Consequences

- The water surface is **not** pixel-art quantised. This is an explicit,
  owner-approved exception to the "never filter pixel art" rule, limited to the
  water surface only. Nothing else changes its sampling.
- Half-resolution simulation plus a full-screen composite is the performance
  plan; the pass must be profiled like any other (`-profile`, PerfStages).
- The old water renderer, its ripples, Store water styles, water options and the
  wet-land hue flag are removed. `IsWet` remains as map data and as a surface
  classification input for lighting.
- A deterministic water surface means replays, screenshots and two clients side
  by side agree frame for frame at the same shard time.

## Removal

`WaterRender`, `WaterRipples`, their probes, `StoreWater`/`StoreWaterPolicy`, the
`WaterRain` lab, the `WaterRender.Flag` hue bit, and the water style / animated
water profile fields and options.

## Staging

1. removal + build green
2. water plane from map data at a fixed level, no waves (visible, testable)
3. FFT normals + sun specular
4. depth absorption + refraction + shoreline foam
5. tides from the shard clock
6. seismic shoreline event
7. interaction foam/wakes + lamp glints
