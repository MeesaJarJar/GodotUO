# Ambient occlusion (roadmap Step 2, ADR-0049)

Layer L1 sub-option of Lighting speed mode. `speed_mode_ambient_occlusion`
exists in the profile and defaults to `false`, but **nothing else exists**: no
Options control, no AO visibility cache, no pass that reads it, no probe. This
page is the acceptance contract for the slice, not a test that can be run
today. No capture, log or release note may claim ambient occlusion until the
items below pass.

Prerequisites: Lighting speed mode on as the parent; ADR-0049's physical
snapshot and structural membership (roadmap Step 1 is gating — without floors,
walls and roofs AO is a screen-space guess with halos); and the existing
sky/direct ambient split (the `SkyLightTerms` probes), because attenuating
ambient must not disturb the lamp or sun terms.

1. **Off parity.** With the sub-option off and the parent on, Classic
   off-before/off-after captures and draw counts must match the same build with
   the feature absent exactly. While off, no AO texture, cache or pass may be
   created; the profile field alone changes no frame.
2. **Ambient only.** With AO on, require the change confined to the ambient
   term. On pixels whose measured visibility bytes are identical, a real
   emitted lamp or sun contribution must be unchanged between AO off and AO on.
   AO must not multiply the emitted terms, add a new brightness policy, or
   replace the night floor and roof dim; state and test their interaction
   rather than assuming AO may drive ambient below the floor.
3. **Sampled factor.** AO is a per-tile `R8` visibility cache sampled nearest
   (rule 7). Fully open sky reads 1.0 (no change). A wall corner, roof
   overhang or enclosed interior reads below 1.0 and darkens ambient only.
   Quantisation is one 1/255 step; report the measured value per fixture
   instead of inferring it.
4. **Unknowns stay open.** Incomplete physical coverage falls back to 1.0
   (unoccluded), never to an invented occluder. Publish the supported domain
   and unknown counters with the capture, as ADR-0049 requires for its rays.
5. **Movement restores light.** Add, remove or move a door, roof or wall and
   require the cache to invalidate and the ambient term to restore. A stale
   dark result that only new blockers can change is a failure.
6. **Bake (optional).** A versioned, data-only cache under `overrides/AO/` must
   validate version and tile bounds; a stale, foreign or out-of-bounds bake is
   ignored and the runtime estimate is used. No bake may be required for
   correctness.
7. **Cost and review.** Record GPU/CPU cost and residency from the physical
   world performance fixture; Debug samples do not establish Release frame
   time. AO-on appearance needs review on the Britain fixtures, including a
   bright plaza and an interior corner. No headless PASS substitutes for that
   review.

When this lands it must add its headless probe and the `lighting_ao` smoke and
scenario line. This page deliberately names no probe path because none exists.
Not established by AO: physical irradiance, global illumination, contact
shadows from art, or per-mobile occlusion.
