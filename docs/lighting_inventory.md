# Lighting inventory — GUO (Godot UO)

Companion to ADR-0039, ADR-0048, ADR-0049. Written in response to the request
for an "AAA realtime lighting" pass: full replacement of UO's light masks and
shadow image masks with realtime emitted light, ambient occlusion, no flat
ambient, and MoGe2-generated normal maps on statics and land.

This document is an **inventory and gap analysis**, not an implementation plan
for a single PR. It records what the client already ships, what is missing, and
the recommended target. Each item cites the file that owns it.

---

## 1. What we already have

### A. Classic realtime lights (ADR-0039) — L1, off by default
Tile-grid light field, CPU. `src/Render/Lights/RealtimeLightField.cs` (36 KB).
- `RealtimeLights` profile toggle (default off). Chat: `-lights`.
- Light offers collected from `AddLight` (classic loop) extended with tile X/Y/Z.
- Per-light reach map cached, recomputed on change; walls/edges block; doors/windows do not.
- Ambient from shard light level via a colour ramp (daylight → dusk → blue-grey at 30).
- Roof dim for covered tiles.
- Drawn into the light target as geometry: land iso-quads with per-corner light colour; tall statics redrawn masked by their own alpha in the flat tile colour.
- Light profile file (radius, tint, energy, falloff curve A..E or custom) read from workspace.
- Spell bursts (`SpellLighting.cs`): temporary coloured lights for fire/energy/heal/lightning.
- Per-frame cost log + ASCII grid dump behind env vars.
- Wall-face classifier (`RealtimeWallFaces.cs`): art silhouette → wall along X/Y, corner, both; light stops at a line from either side.
- Field sampled 4× per tile side, drawn per pixel (texture, not Gouraud).
- Untinted lamps get a warm flame tint. Untinted ambient normalized to classic grey luminance.

**Missing vs. ADR-0039:** nothing major; this is the shipped classic-realtime path.

### B. Lighting speed mode (ADR-0048) — L1, off by default, needs Depth World
Per-pixel GPU lighting on the Depth World. `src/Render/SpeedMode/`.
- `LightingSpeedMode` profile toggle (default off). Options: GUO → Lighting.
- Surface buffer (G-buffer): `R16G16B16A16_SFLOAT`, xy = tile pos relative to origin, z = world Z, w = class+flags. Own depth. Classes 0..6 (none/floor/wall-X/wall-Y/upright/roof/water). Flags: covered, wet, window, translucent.
- One additive screen quad per light into `R16G16B16A16_SFLOAT` light target, cleared to ambient colour. Falloff, facing, visibility (reach map uploaded as `R8G8`), shadow.
- Lamp shadows: per light, nearest N lamps get a polar shadow map (angle × elevation, R32F, min-blended caster distance) from caster cards + wall strips. Caster card uses the animation frame for the direction from light to mobile. Height capped so bodies keep proportions.
- Sun shadows: projected silhouettes via `ProjectedShadowMaskRd.cs` (max one mask, never stack).
- Window light by day: JSON table (`guo/window-light@1`) maps window graphic → opening shape, aspect, floor patch. Shipped built-in set.
- Soften: edge-aware blur, 0..10 steps (default 3), stops at class edges. Labelled "Soften (approximate)".
- Weather in this mode: procedural rain drops/splashes, wetness, puddles, fog (screen pass), reflections in wet ground.
- Water style "lighting" binds the light target.
- Options: `SpeedModeNightFloor` (3%), `SpeedModeSoften` (3), `SpeedModeLampShadows` (6, 0..10), `SpeedModeSunShadows` (on), `SpeedModeWindowLight` (on), `SpeedModeWeather` (on), `SpeedModeFog` (on), `SpeedModeReflections` (on). All apply only while the mode is on.
- Off state byte-identical to classic (no buffer/pass created).
- Requires RenderingDevice (Forward+/Mobile); disabled on Compatibility with a reason.

### C. Physical structure (ADR-0049) — authorized, in progress
Native sprite colour/ordering/picking unchanged; physical geometry is a parallel lighting input.
- Canonical X/Y tiles, native UO Z, metric `ZScale = 4 / (22 * sqrt(2))`.
- Bounded physical snapshot from map/static records + live item/multi state.
- Structural terrain, floors, walls, roofs; unknowns stay explicit.
- Render qualified structure into a bounded light-space depth map, sampled by physical receiver XYZ from the native surface stream.
- Dynamic local visibility and weather shelter using the same structure.
- Measured AO/sky/terrain visibility caches (planned).
- Optional bakes: versioned, data-only local cache/pack content.
- Receiver correspondence: native alpha + sampled art select visibility; analytic surfaces supply physical point/normal.
- Sun completeness: full receiver-to-source corridor including off-screen; opaque hit proves blockage; miss is "unknown" unless full coverage.

### D. Light sources
- `Light.cs`: classic light offer (graphic, position, hue).
- `RealtimeLightEffects.cs`: temporary coloured lights (spell bursts, capped at 16).
- `SpellLighting.cs`: fire/energy/heal/lightning bursts.
- `RealtimeLightProfiles.cs`: item graphic + light id → radius, tint, energy, falloff curve.
- `RealtimeWallFaces.cs`: wall silhouette classifier.

### E. Shadows
- `ProjectedShadowMaskRd.cs`: projected silhouette mask (sun/moon shadows), one max mask, never stack.
- Lamp shadows (polar shadow map, per light, nearest N lamps) — in speed mode.
- No ambient occlusion beyond the planned "measured AO/sky/terrain visibility caches" in ADR-0049.

### F. Normal maps / depth
- **None.** No normal maps are generated or consumed anywhere.
- MoGe (gaussian splats) exists for statics (`tools/moge`, `MogeGump`) but produces splats, not normal maps.
- No MoGe2 in the repo. The user's "MoGe2" refers to a desired tool, not an existing one.

### G. Shader/material
- Speed mode uses `light_fragment.glsl.txt`, `surface_fragment.glsl.txt`, `surface_dynamic.glsl.txt`, `surface_resident.glsl.txt`, `soften_fragment.glsl.txt`, `light_present_fragment.glsl.txt`.
- No normal-map sampling in any shader (no tangent-space normal, no bump mapping).
- Nearest sampling is mandatory for pixel art (AGENTS.md rule 7); any normal-map sampling must be nearest too.

---

## 2. What we do NOT have (gaps vs. the request)

| Requested | Status | Gap |
|---|---|---|
| Replace all light masks with realtime light | Partial | Classic realtime lights (ADR-0039) and speed mode (ADR-0048) both exist but are opt-in; classic light target is still the default. "Full replacement" means making realtime the primary path, not an option. |
| Replace shadow image masks with realtime shadows | Partial | Speed mode has lamp shadows (polar) + sun shadows (projected mask). Classic shadow image masks still used when the option is off. |
| Ambient occlusion | Missing | Only planned (ADR-0049 "measured AO/sky/terrain visibility caches"). No implementation. |
| No ambient light on everything / real emitted light | Partial | Ambient is still a flat ramp from the shard light level. "No ambient" would require removing the ambient term and relying on emitted light only — a new mode. |
| AAA quality realtime lighting in 2.5D | Partial | Speed mode is the AAA-leaning path (per-pixel, shadows, window light, weather, water). Still gated behind an option and still being vetted. |
| MoGe2 normal maps on statics and land tiles | Missing entirely | No normal-map generation tool, no normal-map storage, no normal-map sampling in shaders. MoGe produces splats, not normals. |
| Depth/normal on sprites | Missing | Art has no normal channel. The light field uses art silhouette (wall faces) and Z, not surface normals. |

---

## 3. What we should aim for (target)

A single, coherent "GUO lighting" mode that is the default for new profiles, with classic as the fallback. Concretely:

### Tier 0 — already shipped, keep
- Classic realtime lights (ADR-0039): tile-grid field, wall faces, spell bursts, profiles.
- Speed mode (ADR-0048): per-pixel GPU lighting, lamp + sun shadows, window light, weather, water.
- Physical structure (ADR-0049): bounded physical snapshot, receiver correspondence, sun completeness.

### Tier 1 — finish the in-progress work
- Complete ADR-0049 acceptance (Britain-first structural shadows, door/roof/low-obstacle cases, measured cost, appearance review).
- Promote speed mode from opt-in to "recommended default" once vetted (Moshu's gate).
- Add ambient occlusion (measured AO/sky/terrain visibility caches) as a speed-mode sub-option.
- Add a "no ambient" sub-mode (emitted-light-only) for night scenes.

### Tier 2 — normal maps (new, the MoGe2 piece)
- **Tool:** a new `tools/normalmap_bake/` (or extend `tools/moge`) that takes each static/land sprite's RGBA and produces a tangent-space (or view-space) normal map PNG under `overrides/Normals/Statics/<id>.png` and `overrides/Normals/Land/<id>.png`, same native resolution, same alpha. Candidate backends: a depth-estimation model (MoGe2 if it exists, or a monocular depth model) converted to normals, or a Sobel/heuristic estimator for pixel art. This is a separate research track — no MoGe2 exists today.
- **Client (Art/Texmap/Land):** load normal maps alongside art (mirror the DLSS/SR4x override pattern), expose `TryGetNormal(...)`.
- **Shader:** sample the normal map (nearest) in the speed-mode surface pass; perturb the surface normal for lamp/sun facing. Must respect rule 7 (nearest sampling).
- **Scope:** statics + land tiles only (gumps are UI, no depth needed; mobiles are animated — see below).

### Tier 3 — mobiles (deferred, research-grade)
- Per-frame normal maps for animated sprites are not feasible with the current atlas. Options: (a) upscale/normal-map one representative frame per (body, action) and reuse; (b) a temporal normal estimator. Either is a dedicated project, not a PR.

### Tier 4 — polish
- Shadow quality: soft shadows, contact shadows, self-shadowing on tall statics.
- Light colour temperature (warm torches, cool moonlight) — already partially there via profiles.
- Volumetric light shafts (god rays) for windows/doors.
- Day/night cycle driven by shard clock (already: shard owns the clock).

---

## 4. Recommended next steps (ordered)

1. **Do not** start normal maps until the lighting mode itself is vetted and promoted (Tier 1). Normal maps on a half-finished lighting pipeline waste effort.
2. **Finish ADR-0049** (Britain-first structural shadows, measured cost, appearance review) — this is the gating work.
3. **Add ambient occlusion** as a speed-mode sub-option (measured AO caches).
4. **Research normal-map generation** (MoGe2 or alternative) as a separate tool track; produce a small proof-of-concept on 10 statics before scaling.
5. **Decide on mobiles** (Tier 3) only after statics/land normals ship.

---

## 5. What I can do now (pick)

- **A.** Add a `-realtimelights` / `-speedmode` recap and a "Lighting" status line to the Sr4xGump-style overlay so you can see which lighting mode is active (quick, low risk).
- **B.** Write the design doc for the normal-map tool (backend choice, file format, client seam) as `docs/normalmap_bake.md` + `tools/normalmap_bake/README.md` (scaffold only, no implementation).
- **C.** Start implementing ambient occlusion (measured AO caches) per ADR-0049.
- **D.** Nothing — this inventory is the deliverable; you decide the next sprint.

My recommendation: **B** first (it unblocks the MoGe2 track with a concrete format and seam), then **C** (AO is the next lighting gap after shadows). Normal maps (Tier 2) come after the lighting mode is vetted.