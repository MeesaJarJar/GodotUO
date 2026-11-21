# tools/dlss5_bake -- offline DLSS5 static-art bake

Runs every **static** sprite in your UO install once through the local DLSS5
neural-rendering network and writes same-resolution RGBA PNG overrides. This is
a **one-time offline bake**: the client never runs a model, Python, ONNX or an
external process. It only loads and draws the PNGs.

The network and its proprietary weights live in your own `DLSS` folder (for
example `D:\repos\DLSS`, set as `UO_DLSS_SRC`). Nothing here copies, downloads
or commits them.

## Commands

```
python tools\dlss5_bake\run.py count
python tools\dlss5_bake\run.py bake [--limit N] [--ids 0x1117,4375] [--force]
python tools\dlss5_bake\run.py verify
python tools\dlss5_bake\run.py report
```

Or the launcher pair: `launchers\pipeline\06_dlss5_bake.bat <subcommand>`.

`bake` needs `UO_DLSS_SRC` (the folder holding `comfyui-dlss5-pre-rtx` and
`dlss5-standalone`) and `UO_DLSS_WEIGHTS` (defaults to
`<UO_DLSS_SRC>/dlss5-standalone/weights/dlssnr-weights-logical.safetensors`).
Set them in `launchers/_shared/config.local.bat` or the environment. The tool
also needs the Python that has torch + CUDA (`UO_PYTHON`, here `D:\python312`).

## Output

- `<override_root>/DLSS/Statics/<decimal id>.png` -- native WxH, 8-bit RGBA,
  alpha byte-identical to the source sprite. `<override_root>` is
  `GUO_ART_OVERRIDE`, else `%APPDATA%/GUO/overrides`.
- `<override_root>/DLSS/manifest.json` -- backend, the exact settings, and one
  row per sprite (sizes, sha256, mean RGB delta, source hash, timestamp). The
  client does **not** read it.
- `build/dlss5_bake/native/` -- the staged native PNGs `verify` compares against.
- `build/dlss5_bake/ab_contact_sheet.png` and `bake_report.json` -- the report.

## Settings

Fixed to the captured A/B profile (no sliders): `profile=cinematic`,
`intensity=1.0`, `detail_strength=1.0`, `colour_strength=1.0`,
`detail_radius=4.0`, `frame_index=0`, `processing_scale=1.0`, CUDA, fp16 fast.

## Alpha

Transparent UO pixels are black; feeding that to the network produces dark
halos. Before inference every transparent pixel borrows the RGB of the nearest
opaque pixel (Euclidean; scipy when present, iterative dilation otherwise).
After inference the **original** alpha is re-attached and verified byte-for-byte.

## Resume

`bake` skips a sprite when the manifest row's `source_sha256` still matches the
decoded pixels and the baked PNG exists. `--force` re-bakes everything.
Progress prints every 25 sprites; `verify` exits non-zero if any PNG is the
wrong size, changed the alpha, or barely changed its RGB.

## Time

One 320px-class inference is sub-second on the RTX 4070 once the model is
loaded; a full sweep is a few thousand sprites and runs unattended.
