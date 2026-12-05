# Normal-map bake and client seam (roadmap Step 3)

Layer: offline tool plus L2 data today. The shader that samples normals is
**not implemented** (roadmap Step 3): the G-buffer carries no art UV, so the
light pass cannot read a per-sprite normal yet. This page is the bake and seam
acceptance contract. Steps 1–3 can be exercised now (step 3 by inspection or a
Debug one-off, since no seam probe exists); any claim about shaded output,
lighting quality or land coverage is out of scope and must not be inferred from
them.

1. **Bake a sample.** Pick at least ten statics covering opaque, alpha-cut,
   tall and flat art, record their decimal graphic ids, and run
   `python tools\normalmap_bake\run.py bake --ids <ids> --force --out <external evidence dir>`.
   Require exit zero and one PNG per id at `Normals/Statics/<decimal>.png`
   under that root. The bake loop currently iterates **statics only**; it
   creates an empty `Normals/Land/` and never bakes land, so a land claim is a
   failure until that path exists.
2. **Geometry and alpha.** For every baked PNG require: 8-bit RGBA; WxH equal
   to the native source sprite's WxH; the alpha channel byte-identical to the
   source alpha; RGB a unit normal in the OpenGL convention (R = X, G = Y,
   B = Z, 128 = 0); and fully transparent source texels stored as the flat
   `(128,128,255,0)` normal. `normalmap_engine.estimate` is the v0 Sobel
   reference and does preserve alpha, but the tool's `verify` command currently
   prints a statics file count only, so this step needs a separate image diff
   or an added check. A wrong-size, alpha-changed or non-normalised PNG is a
   failed bake.
3. **Client seam loads.** With `GUO_ART_OVERRIDE` pointing at the bake root,
   confirm both folders are scanned and the sample resolves:
   `ArtLoader.TryGetNormalPath(isLand, graphic, out path)` true, and
   `Art.TryGetNormal` / `Texmap.TryGetNormal` returning a texture whose WxH
   matches the PNG. Missing or undecodable files must return false and leave
   native art untouched. Note the seam does **not** compare the PNG size to the
   native sprite and does not check alpha; it loads whatever decodes. It also
   reports `0x0` WxH from `Texmap.TryGetNormal` on a cache hit today, so measure
   the texture, not the out-parameters. Wrong-size art is therefore rejected by
   step 2 or not at all. No probe exists for the seam today, so this step is
   code inspection plus a Debug one-off until one is added. This proves loading,
   not lighting.
4. **Off is flat.** With no normals present, or with sampling not wired (the
   current build), Classic off-before/off-after captures and draw counts must
   match exactly: no new texture bind, no new draw, no change to the flat
   class-derived facing. What "on" will be allowed to change is defined in
   roadmap Step 3: a missing map or flat normal `(0,0,1)` reproduces today's
   facing, byte for byte.
5. **Nearest only.** Any normal texture is sampled nearest-neighbour (AGENTS.md
   rule 7): no linear filter, no mip chain, no resolution change. A filtered
   normal map is a failed result even if it looks smoother.

Not established by this scenario: a visible lighting change, Sobel quality on
real art beyond the sample, land normal coverage, bake cost, MoGe2 or any
monocular-depth backend (none exists in the repo), or that a normal-map shader
exists at all.
