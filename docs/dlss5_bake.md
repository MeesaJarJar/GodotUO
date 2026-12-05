# DLSS5 bake (offline static-art overrides)

GUO can draw **pre-baked PNG replacements for static art** produced offline by
a separate tool. There is **no runtime inference** in the client: no model, no
ONNX, no Python, no external process, no downloads. The client only scans a
folder, loads PNGs and draws them. The proprietary DLSS5 weights live outside
this repository.

## On-disk layout

`<override_root>/DLSS/`

- `Statics/<decimal_graphic_id>.png` — one native-resolution, 8-bit RGBA PNG
  per static (e.g. `4375.png`). The graphic id is written in **decimal**, the
  same convention as the existing `Art/Statics/<id>.art` overrides. Alpha is
  preserved verbatim. These are **not** upscales: each is the same WxH as the
  native sprite and is drawn 1:1.
- `manifest.json` — written by the bake tool (intensity / profile provenance).
  The client does **not** read it; it only scans the `Statics` PNG folder.

`<override_root>` is `ArtLoader.OverrideDir()`: the `GUO_ART_OVERRIDE`
environment variable, else `%APPDATA%/GUO/overrides`.

Only **statics** are baked. Land tiles are never baked; the resolver returns
false for `isLand = true`, and `LandView` is unchanged.

## Settings (Profile — JSON keys are snake_case)

| Field | JSON key | Default | Meaning |
|---|---|---|---|
| `DlssBake` | `dlss_bake` | `true` | Master toggle. |
| `DlssBakeIntensity` | `dlss_bake_intensity` | `1.0` | Provenance only; mirrors the bake manifest. |
| `DlssBakeProfile` | `dlss_bake_profile` | `2` | Provenance only (2 = cinematic). |

The two provenance fields are not consulted by the renderer. The default is
**on**; there is no Options checkbox (use the chat command below).

## Toggle

`-dlss` (chat) flips `DlssBake`, clears the DLSS texture cache
(`Arts.RefreshAllDlss()`) and rebuilds chunk meshes (`ThemeManager.Reapply`),
mirroring the EnhancedHD toggle. When `dlss_bake = false` the render path is
**byte-identical to classic**: the resolver returns immediately, there are no
new draw calls and no state-changing cache work, and the chunk-mesh exclusion
guard falls through to the native path.

## Rendering rules

- Bakes are drawn 1:1 (`scale = Vector2.One`): the PNG dimensions must equal
  the native sprite's WxH, otherwise the bake is rejected and native art is
  drawn.
- **Nearest-neighbour only** (AGENTS.md rule 7, `default_texture_filter=0`).
  DLSS textures are deliberately **not** registered in the HD sampler sets
  (`_hdTextures` / `_hdScales`), so they never inherit the user's `HdFilter`
  (which may be Linear).
- An HD pack override wins when both an HD and a DLSS bake exist for the same
  graphic (`TryGetBaked` calls `TryGetHd` first, then `TryGetDlss`).
- Statics with a bake are excluded from chunk-mesh baking so the sprite path
  draws them.
- A missing, unreadable, or wrong-sized PNG can never break rendering: it is
  negatively cached and native art is drawn.

The original `hue` vector is passed through unchanged, exactly as in the HD
path (hued objects keep the classic palette treatment).
