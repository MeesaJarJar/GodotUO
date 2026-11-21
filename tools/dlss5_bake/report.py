"""A before/after contact sheet and a machine-readable bake report.

Both are generated output: they go under Config.build, never beside the game
data and never in the override folder the client scans.
"""

from __future__ import annotations

import json
from pathlib import Path

import numpy as np
from PIL import Image, ImageDraw

import art_png
from bake import load_manifest, override_root

CHECKER = (58, 58, 58)
CHECKER_ALT = (74, 74, 74)
PAIRS = 12


def _checker(width: int, height: int) -> Image.Image:
    tile = 8
    image = Image.new("RGB", (max(width, 1), max(height, 1)), CHECKER)
    draw = ImageDraw.Draw(image)
    for y in range(0, height, tile):
        for x in range(0, width, tile):
            if (x // tile + y // tile) % 2:
                draw.rectangle((x, y, x + tile - 1, y + tile - 1), fill=CHECKER_ALT)
    return image


def _paste(canvas: Image.Image, rgba: Image.Image, at: tuple[int, int]) -> None:
    backdrop = _checker(rgba.width, rgba.height)
    backdrop.paste(rgba, (0, 0), rgba)
    canvas.paste(backdrop, at)


def build_report(cfg, *, out: str | Path | None = None, report_out: str | Path | None = None) -> dict:
    root = override_root(out)
    statics_dir = root / "DLSS" / "Statics"
    staging = cfg.build / "dlss5_bake" / "native"
    manifest = load_manifest(root / "DLSS" / "manifest.json")
    rows = manifest["statics"]

    report_dir = Path(report_out).expanduser() if report_out else cfg.build / "dlss5_bake"
    report_dir.mkdir(parents=True, exist_ok=True)

    chosen = sorted(rows, key=lambda key: int(key))[:PAIRS]
    pairs = []
    for name in chosen:
        native_path = staging / f"{name}.png"
        baked_path = statics_dir / f"{name}.png"
        if not native_path.is_file() or not baked_path.is_file():
            continue
        nw, nh, native_bytes = art_png.decode_rgba(native_path.read_bytes())
        bw, bh, baked_bytes = art_png.decode_rgba(baked_path.read_bytes())
        pairs.append(
            (
                name,
                Image.frombytes("RGBA", (nw, nh), native_bytes),
                Image.frombytes("RGBA", (bw, bh), baked_bytes),
            )
        )

    if pairs:
        cell_w = max(max(native.width, baked.width) for _, native, baked in pairs) + 24
        cell_h = max(max(native.height, baked.height) for _, native, baked in pairs) + 32
        columns = 4
        rows_n = (len(pairs) + columns - 1) // columns
        sheet = Image.new("RGB", (cell_w * columns * 2, cell_h * rows_n), CHECKER)
        draw = ImageDraw.Draw(sheet)
        for index, (name, native, baked) in enumerate(pairs):
            column = index % columns
            row = index // columns
            x = column * cell_w * 2
            y = row * cell_h
            _paste(sheet, native, (x, y + 24))
            _paste(sheet, baked, (x + cell_w, y + 24))
            draw.text((x + 4, y + 4), f"{name} native", fill=(230, 230, 230))
            draw.text((x + cell_w + 4, y + 4), f"{name} DLSS5", fill=(230, 230, 230))
        sheet.save(report_dir / "ab_contact_sheet.png", "PNG")

    summary = {
        "backend": manifest.get("backend"),
        "settings": manifest.get("settings"),
        "statics_baked": len(rows),
        "pairs_shown": len(pairs),
        "contact_sheet": str(report_dir / "ab_contact_sheet.png") if pairs else None,
    }
    with (report_dir / "bake_report.json").open("w", encoding="utf-8") as handle:
        json.dump(summary, handle, indent=2, sort_keys=True)
        handle.write("\n")
    return summary
