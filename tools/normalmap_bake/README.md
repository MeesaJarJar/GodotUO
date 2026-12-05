# tools/normalmap_bake -- offline normal-map bake for statics and land

Produces tangent-space normal maps for UO static art and land tiles, used by the
speed-mode lighting pass to perturb surface normals (depth, AO-ish contact).
**Offline only**: the client never runs a model; it only loads PNGs from
`<override_root>/Normals/`.

## Status
Scaffold only. Two backends are planned:

1. **Sobel/heuristic (this tool, v0)** -- a pure-Python estimator that derives
   a normal from luminance gradients + alpha edges. Fast, no deps, low quality
   on flat-shaded pixel art. Good for proving the client seam.
2. **MoGe2 / monocular depth (future)** -- a depth-estimation model converted
   to normals. No MoGe2 exists in any repo yet; this is a separate research
   track. When available, drop it in as `backend=moge2`.

## Commands
```
python tools\normalmap_bake\run.py count
python tools\normalmap_bake\run.py bake [--limit N] [--ids ...] [--force]
python tools\normalmap_bake\run.py verify
```

## Output
- `<override_root>/Normals/Statics/<decimal id>.png` -- native WxH, 8-bit RGBA (RGB = normal, A = source alpha).
- `<override_root>/Normals/Land/<decimal id>.png` -- same.
- `<override_root>/Normals/manifest.json` -- backend + per-sprite rows.

## Normal encoding
Tangent-space, OpenGL convention (Y up): R = X, G = Y, B = Z, all in
[0,255] with 128 = 0. Alpha = source alpha (0 stays 0). Nearest sampling
(rule 7).

## Integration (scaffold)
Client seam: `ArtLoader` scans `overrides/Normals/Statics` and `overrides/Normals/Land`;
`Art.TryGetNormal` / `Texmap.TryGetNormal` expose them. **No shader samples
them yet** — the speed-mode surface pass does not consume normal maps (it has
no art UV in the G-buffer). That is the next graphics step; see
`docs/lighting_roadmap.md` Step 3. Off / no normal map = flat shading (current
behavior).