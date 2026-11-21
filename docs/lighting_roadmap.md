# Lighting roadmap — from speed mode to AAA + normal maps

Companion to `docs/lighting_inventory.md` and ADR-0039/0048/0049. Ordered,
each step buildable and independently verifiable.

---

## Step 1 — Complete ADR-0049 (structural shadows) [gating]

The physical snapshot and receiver correspondence are in the tree. Remaining:
- Britain-first acceptance: native structural shadow positive, ground-caster /
  upper-floor negative, tall-caster / roof positive; source-isolated captures.
- Door add/remove/move restores light (no stale mask).
- Closed/open door + low-first/high-second obstacle.
- Measured GPU/CPU cost + supported-domain counters.
- Appearance review of bright plaza, awning shadows, upper surfaces, player readability.

Owner: graphics engineer with a live Britain fixture. Not shippable blind.

## Step 2 — Ambient occlusion (measured AO caches)

**Why it needs Step 1:** AO reads the same physical structure (floors, walls,
roofs) to estimate sky/terrain visibility. Without structural membership, AO
is a brute-force screen-space guess with halos.

Implementation slices:
1. **Profile:** `SpeedModeAmbientOcclusion` (added, default off).
2. **Snapshot:** build a bounded AO visibility cache per tile from the physical
   snapshot (rays to a small sky hemisphere, N=8, cached on structure change).
3. **Light pass:** multiply the ambient term by the AO factor read from a
   tile texture (R8, nearest). Cover/roof dims reuse the existing roof dim.
4. **Bake option:** versioned, data-only local cache under `overrides/AO/`
   (optional, for static shards).
5. **Probe + scenario:** `lighting_ao` line; off = byte-identical.

## Step 3 — Normal maps (statics + land)

**Hard prerequisite (architecture):** the G-buffer stores tile position, Z and
class/flags — **not art UVs**. The light pass cannot sample a per-sprite normal
map without the art UV. So this step requires a G-buffer change:

1. **G-buffer channel:** add the art UV (or the normal-atlas UV) to the surface
   buffer. Current format is `R16G16B16A16_SFLOAT` (xy=tile, z=Z, w=class/flags).
   Options:
   - Add a second `R16G16_SFLOAT` attachment for art UV (cheapest, no format change).
   - Or repack `w` and add a separate normal-atlas index.
2. **Normal atlas:** `tools/normalmap_bake` writes per-sprite PNGs; at load,
   pack them into a `Texture2DArray` or atlas (native res, nearest).
3. **Surface pass:** sample the normal map at the art UV, encode it into the
   new attachment (or the spare `w` if repacked).
4. **Light pass:** read the normal, transform to world space (view-space
   tangent or screen-space derivative), replace the class-derived `facing`
   term with `dot(normal, toLight)`.
5. **Off/missing:** flat normal `(0,0,1)` → current facing; byte-identical.

**Tool backend:** `tools/normalmap_bake` ships a Sobel estimator (v0). A MoGe2 /
monocular-depth backend is a separate research track (no MoGe2 exists in any
repo today). Ship v0 first on 10 statics, review, then scale.

## Step 4 — No-ambient / emitted-only mode

- Profile `SpeedModeEmittedOnly` (new, default off).
- Light pass clears the light target to black (not ambient) and relies on
  emitted light + AO. Night scenes only; day scenes need the sun term.
- Requires Step 2 (AO) so unlit interiors don't look flat black.

## Step 5 — Mobiles

- Per-frame normal maps / SR: research-grade. Use one representative frame per
  (body, action) for normals; reuse across frames. Separate project.

---

## What is already shipped (this branch)
- `docs/lighting_inventory.md` (audit).
- `tools/normalmap_bake/` (Sobel v0 + `run.py`; count/bake/verify).
- `ArtLoader` normal-map scan (`Normals/Statics`, `Normals/Land`) +
  `TryGetNormalPath`; `Art.TryGetNormal`, `Texmap.TryGetNormal` (client seam).
- `Profile.SpeedModeAmbientOcclusion` (default off, scaffold).
- Mobile animation SR: cache + enqueue + draw swap for the main tiled path
  (shadows/sitted native); `SrKind.Animation` with `FrameKey`.
- `-lights` chat toggle; `-sr4xstats` anim counters.

## What cannot be done blind
Steps 1–4 touch the RenderingDevice surface/light passes. They need a live
window and capture diff on each slice. Modifying those shaders without visual
verification risks a black world or wrong occlusion. They are scoped here for a
graphics sprint, not folded into a resolver PR.