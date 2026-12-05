# ADR-0051: Neural terrain variants in Labs

## Status

Accepted for the L4 experiment (2026-11-22). No approval to promote to L1,
merge or ship is implied.

## Date

2026-11-22

## Last Verified

2026-11-22

## Decision Makers

Owner scope for the L4 lab brief; implementation proposed for review.

## Summary

Add a default-off L4 lab that asks a local sidecar for one small PNG per 3x3
land-material layout and per-tile variant, caches the replies in bounded 4x4
atlas pages, and draws the page cell instead of native land art. The client
never generates, trains or launches the sidecar; off-state rendering is the
existing theme/season path.

## Engine Compatibility

| Field | Value |
|-------|-------|
| **Engine** | Godot 4.7.2 stable mono / .NET 8 |
| **Domain** | Rendering, assets, networking (loopback HTTP) |
| **Knowledge Risk** | LOW — uses already-shipped `Image`, `ImageTexture`, `HttpClient` and the existing batch draw path |
| **References Consulted** | `docs/architecture/ADR-0001`, `ADR-0002`, `ADR-0004`, existing `src/Assets/VariantAtlas.cs`, `src/Game/Map/ChunkMesh.cs`, `src/Labs/README.md` |
| **Post-Cutoff APIs Used** | None |
| **Verification Required** | Headless probe, Debug `GuoLabs=true` build, fake-server HTTP decode, off/on live frames; no export |

## ADR Dependencies

| Field | Value |
|-------|-------|
| **Depends On** | ADR-0001/0002 (canvas batcher seam), ADR-0004 (chunk mesh), the L4 labs policy in `AGENTS.md` |
| **Enables** | Future L1 decision on generated terrain variants, once off-state parity and generation ownership are settled |
| **Blocks** | None |
| **Ordering Note** | Reads the same land draw seams as themes; do not merge concurrently with another change that rewrites `CountLand` or `DrawFlat` without re-running the probe |

## Context

### Problem Statement

Native UO land repeats a small set of art tiles. A neural model could give
adjacent grass, dirt, sand and rock cells distinct variants without changing
map data, but generation is slow, external and experimental. Shipping that as a
core renderer change, a pack or an L1 option would put a model/service
dependency into the client and make off-state parity hard to prove.

### Current State

`VariantAtlas` maps whole themed PNGs onto graphics inside active zones.
`ChunkMesh` groups and bakes land quads, and `LandView` draws flat land when it
is not in the mesh. Both construct the source rect from the image's full width
and height. There is no per-tile page cache, no HTTP path and no lab for
terrain variants.

### Constraints

- L4 only: `src/Labs/<feature>/`, Debug `GuoLabs=true`, never in an export.
- Default-off; a session toggle, no profile field, no pack. The client never
  starts the sidecar; the loopback service is an explicit L4 dependency.
- Ported-file seams must be `#if GUO_LABS` and marked `PORT DEVIATION (GUO)`.
- Native pixel art keeps nearest-neighbour sampling.
- The client must not start, train or download a model, and failure text must
  name the dependency doctor without raw exceptions.
- Generation owns the GPU/model; the client owns transport, decode, cache and
  draw.

### Requirements

- Classify a tile's 3x3 neighbourhood from MapGen material tables.
- Hash the nine classes and facet into a stable layout key. The finetuned
  sidecar reads the classes, so one page serves every centre graphic with that
  layout; the centre graphic is only the sidecar's request hint.
- Cache one 4x4 page per layout and kind; land cells 44x44, texmap cells 64x64.
- Keep pages LRU-bounded to 256 (512 ceiling), never evict a page with a request
  in flight, and defer every PNG decode to the main thread.
- Dirty only the affected chunks when a page cell fills.
- Off state must be identical to today: no page lookup, no requests, no cost.

## Decision

Implement the lab in `src/Labs/TerrainVariants/` with these seams:

1. `VariantAtlas.VariantImage` carries `Uv`, set to the full image by the theme
   loader/preview. New `VariantKind.Texmap` names the 64x64 stretched source.
2. `VariantAtlas.Resolve`, after previews and before the theme loop, asks
   `GUO.Labs.TerrainVariants.Resolve` for a filled page cell under `GUO_LABS`.
3. `ChunkMesh.CountLand` calls `TerrainVariants.Ensure` at its head, groups by
   `land.ThemedVariant.Texture` in both flat and stretched branches, and writes
   the cell's `Uv`. `LandView.DrawFlat` uses the same `Uv`.
4. `GameScene.Update` pumps completed downloads on the main thread. Each fill
   dirties the waiting chunks and calls `ThemeManager.Touch()` once per batch.

A small HTTP client GETs
`/api/layout?layout=<nine comma-separated classes>&graphic=<id>&variant=<0..15>&kind=land|texmap`
from `http://127.0.0.1:8767` by default. It never shells out. The sidecar is the
owner's external Tessa tile server; the default doctor text names
`python scripts/tile_server.py`, and `GUO_TERRAIN_VARIANTS_SERVER` overrides the
address. The probe's optional fake server returns fixed colour PNGs so client
tests do not depend on training.

### Architecture

```
Land/ChunkMesh.Build
  CountLand -> TerrainVariants.Ensure(land)
                |-- classify 3x3 (MapGen tables; transitions Unknown)
                |-- FNV-1a layout key + variant = hash(x,y) % 16
                |-- filled cache cell -> land.ThemedVariant (Texture + Uv)
                `-- miss -> request (pending flag), leave native
GameScene.Update
  Pump -> dequeue (threadpool completed GET)
        -> main-thread Image.LoadPngFromBuffer / resize / BlitRect
        -> ImageTexture.Update(page)
        -> dirty waiting chunks + ThemeManager.Touch()
Draw
  VariantAtlas.Resolve -> TerrainVariants.Resolve -> cached VariantImage or null
  ChunkMesh.TryAddLand / LandView.DrawFlat -> Texture + Uv
```

### Key Interfaces

```csharp
// VariantAtlas seam, after preview and before themes.
if (kind is VariantKind.Land or VariantKind.Texmap)
{
    var img = GUO.Labs.TerrainVariants.Resolve(world, x, y, kind, graphic);
    if (img != null) return img;
}

// ChunkMesh head, before grouping.
GUO.Labs.TerrainVariants.Ensure(land);
```

### Implementation Guidelines

- Keep every reference outside `src/Labs/` inside `#if GUO_LABS`.
- Copy material tables from MapGen and attribute them in the lab; do not invent
  UO ids.
- Treat edge/blend ids as Unknown; interior pools are checked first.
- Use `land.OriginalGraphic`, not the seasonal `Graphic`, for classification.
- Decode only on the main thread; the background task may read bytes only.
- Report failure once in plain text; do not put raw exception text on screen.
- Do not persist the toggle, prefetch, or add an Options panel.

## Alternatives Considered

### Alternative 1: L1 client option with an in-process model

- **Description**: Run a small model in the client and generate variants on the
  fly as an ordinary option.
- **Pros**: One process, no sidecar.
- **Cons**: Adds model/runtime weight, GPU contention and a persistent user
  setting to a core renderer; impossible to prove off-state parity cheaply.
- **Estimated Effort**: High.
- **Rejection Reason**: Generation and AI belong in the editor/Labs, and the
  experiment is not ready for L1.

### Alternative 2: L2 pack of pre-generated tiles

- **Description**: Ship a typed pack of per-tile variants and select them with
  existing theme rules.
- **Pros**: No runtime service; offline.
- **Cons**: A pack cannot express a 3x3-context-dependent layout without a huge
  crossed product, and experiments should not be installed as content yet.
- **Estimated Effort**: Medium.
- **Rejection Reason**: Poor fit for the context-dependent output; keep the
  transport/cache experiment separate from pack format design.

## Consequences

### Positive

- No core renderer profile, packet or export change.
- The model can evolve in another repository without rebuilding the client.
- The page cache bounds memory and request count; off mode costs one static
  false check in the lab-guarded seam.
- The same `Uv` field fixes page-cell source rects for both flat and stretched
  land and keeps themes working.

### Negative

- A local sidecar is an L4 exception to "no Python/network" that must not leak
  into L1 or a release.
- Visible chunk edges can see Unknown neighbours until streaming catches up.
- Evicted pages leave already-drawn textures alive until released.
- Only client transport/decode/cache/draw is proven; the model's visual quality
  is outside this ADR.

### Neutral

- Variant selection is deterministic per tile coordinate, not animated.
- A sidecar restart requires `uopterrain retry` or a session toggle.

## Risks

| Risk | Probability | Impact | Mitigation |
|------|------------|--------|-----------|
| Loopback service not running | High in dev | Tiles stay native, one plain-text error | Doctor command; README start line; no retries |
| Page cache grows or evicts hot layouts | Medium | Memory bound or flicker | 32-page LRU default, 128 ceiling, per-page cell flags |
| Main-thread decode hitch | Medium | Brief stutter | Small fixed cells, one batch per frame, bounded queue |
| Ported-file drift | Medium | Merge conflict | Three guarded seams, each marked `PORT DEVIATION (GUO)` |
| Accidental export | Low | Unsupported binary | `src/Labs/**` compile exclusion for non-Debug/non-opt-in |

## Performance Implications

| Metric | Before | Expected After | Budget |
|--------|--------|---------------|--------|
| CPU (frame time) | Baseline | Off: one static false check per counted land. On: one 3x3 lookup per counted land plus one tiny decode per filled cell | No measurable off-state regression; decodes bounded per frame by completed queue |
| Memory | Baseline | At most 32 pages × 176² or 256² RGBA (about 4–8 MB) plus managed lists | 32-page default, 128 ceiling |
| Load Time | Baseline | None until enabled | No startup work |
| Network | 0 | One loopback GET per layout/kind/variant cell, 44/64 PNG | Loopback only; 15 s timeout; no retry storm |

## Migration Plan

1. Add `Uv` and `Texmap`, then the lab files; confirm normal and `GuoLabs=true`
   Debug builds.
2. Run `TerrainVariantsProbe` headless. With a fake sidecar, run its HTTP leg.
3. Enable `uopterrain on` on a scratch client; capture off/on frames and page
   counts. Disable and confirm the original frames return.
4. Keep the feature in Labs until the owner decides on promotion.

**Rollback plan**: delete `src/Labs/TerrainVariants/`, remove the three guarded
seams and the `Uv` consumers; the original full-image path still has `Uv` set.
No data, profile or server change to undo.

## Validation Criteria

- [x] Normal build and Debug `GuoLabs=true` build succeed.
- [x] Probe passes classifier ranges, transition Unknown, 9-cell order, key
      stability, page cell sizes, LRU bound and off-state null.
- [x] Fake-server HTTP leg decodes a fixed PNG into the right page cell.
- [ ] Off/on live frames and chunk-edge appearance captured in the scenario run.
- [ ] No export contains `TerrainVariantsProbe` or the lab seam.

## GDD Requirements Addressed

Foundational — no GDD requirement. This experiment enables a future decision
on generated terrain visuals by proving the client transport, page cache and
draw seam in isolation.

## Related

- [Weather lab](ADR-uoplus-weather-lab.md) for the L4 command/registration and
  default-off pattern.
- `godot/GUO/src/Labs/TerrainVariants/README.md`
- `tools/scenarios/client/terrain_variants.md`
- `tools/mapgen/MapGen/Data/TileTables.cs`,
  `tools/mapgen/MapGen/IR/LandIdClassifier.cs`,
  `tools/mapgen/MapGen/presets/transitions.guo.json`
