"""Re-reads every baked PNG and proves it is a safe 1:1 replacement.

Three things must hold for each sprite: the size is unchanged, the alpha is
byte-identical to the native sprite, and the RGB actually moved (a bake that
did nothing is a silent failure). The manifest's mean_abs_delta is refreshed.
"""

from __future__ import annotations

from pathlib import Path

import numpy as np

import art_png
from bake import load_manifest, override_root, save_manifest


def verify(cfg, *, out: str | Path | None = None) -> dict:
    root = override_root(out)
    statics_dir = root / "DLSS" / "Statics"
    staging = cfg.build / "dlss5_bake" / "native"
    manifest_path = root / "DLSS" / "manifest.json"
    manifest = load_manifest(manifest_path)
    rows = manifest["statics"]

    checked = failures = 0
    problems: list[str] = []

    for name, row in sorted(rows.items(), key=lambda kv: int(kv[0])):
        baked_path = statics_dir / f"{name}.png"
        native_path = staging / f"{name}.png"
        if not baked_path.is_file():
            problems.append(f"{name}: baked PNG missing")
            failures += 1
            continue
        if not native_path.is_file():
            problems.append(f"{name}: staged native PNG missing")
            failures += 1
            continue
        try:
            bw, bh, baked_bytes = art_png.decode_rgba(baked_path.read_bytes())
            nw, nh, native_bytes = art_png.decode_rgba(native_path.read_bytes())
        except ValueError as error:
            problems.append(f"{name}: {error}")
            failures += 1
            continue

        checked += 1
        if (bw, bh) != (nw, nh):
            problems.append(f"{name}: {bw}x{bh} != native {nw}x{nh}")
            failures += 1
            continue

        baked = np.frombuffer(baked_bytes, dtype=np.uint8).reshape(bh, bw, 4)
        native = np.frombuffer(native_bytes, dtype=np.uint8).reshape(nh, nw, 4)
        if not np.array_equal(baked[..., 3], native[..., 3]):
            problems.append(f"{name}: alpha differs from native")
            failures += 1
            continue

        delta = float(np.mean(np.abs(baked[..., :3].astype(np.float32) - native[..., :3].astype(np.float32))))
        if delta <= 0.5:
            problems.append(f"{name}: RGB barely changed (mean |delta| {delta:.3f})")
            failures += 1
            continue
        row["mean_abs_delta"] = round(delta, 4)

    save_manifest(manifest_path, manifest)
    return {
        "checked": checked,
        "failures": failures,
        "problems": problems,
        "manifest": str(manifest_path),
    }
