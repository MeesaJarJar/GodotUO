"""Offline normal-map bake (Sobel v0).

    python tools\\normalmap_bake\\run.py count
    python tools\\normalmap_bake\\run.py bake [--limit N] [--ids ...] [--force]
    python tools\\normalmap_bake\\run.py verify

See tools/normalmap_bake/README.md.
"""

from __future__ import annotations

import argparse
import hashlib
import json
import sys
import time
from pathlib import Path

HERE = Path(__file__).resolve().parent
TOOLS = HERE.parent
if str(HERE) not in sys.path:
    sys.path.insert(0, str(HERE))
if str(TOOLS) not in sys.path:
    sys.path.insert(0, str(TOOLS))
if str(TOOLS / "art_extract") not in sys.path:
    sys.path.insert(0, str(TOOLS / "art_extract"))

import numpy as np  # noqa: E402

import art_png  # noqa: E402
from guo import config as guo_config  # noqa: E402
import normalmap_engine as nme  # noqa: E402

# Reuse art_dump from dlss5_bake
import importlib.util

_spec = importlib.util.spec_from_file_location("dlss_art_dump", TOOLS / "dlss5_bake" / "art_dump.py")
_ad = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(_ad)
iter_statics = _ad.iter_statics
count_statics = _ad.count_statics


def override_root(explicit=None):
    import os

    if explicit:
        return Path(explicit).expanduser()
    env = os.environ.get("GUO_ART_OVERRIDE")
    if env:
        return Path(env).expanduser()
    if os.name == "nt":
        appdata = os.environ.get("APPDATA")
        if appdata:
            return Path(appdata) / "GUO" / "overrides"
    return Path(os.environ.get("XDG_CONFIG_HOME", Path.home() / ".config")) / "GUO" / "overrides"


def verify(cfg, *, out: str | Path | None = None) -> dict:
    """Re-read every baked normal PNG and prove it is a safe 1:1 overlay.

    Four things must hold per sprite: the size is the staged native sprite's,
    the file is 8-bit RGBA (art_png.decode_rgba accepts nothing else), the
    alpha is byte-identical to the native sprite (a normal map must not change
    coverage), and the normal is not one constant across the sprite -- a flat
    map perturbs no lighting, so a bake that produced it did nothing.
    """
    root = override_root(out)
    statics_dir = root / "Normals" / "Statics"
    staging = cfg.build / "dlss5_bake" / "native"
    paths = sorted(statics_dir.glob("*.png")) if statics_dir.is_dir() else []

    checked = failures = 0
    problems: list[str] = []

    for path in paths:
        name = path.stem
        native_path = staging / f"{name}.png"
        if not native_path.is_file():
            problems.append(f"{name}: staged native PNG missing ({native_path})")
            failures += 1
            continue
        try:
            bw, bh, baked_bytes = art_png.decode_rgba(path.read_bytes())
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

        rgb = baked[..., :3].reshape(-1, 3)
        if rgb.size and bool(np.all(rgb == rgb[0])):
            problems.append(f"{name}: normal map is flat (every texel carries the same RGB)")
            failures += 1

    return {
        "dir": str(statics_dir),
        "staging": str(staging),
        "checked": checked,
        "failures": failures,
        "problems": problems,
    }


def main(argv=None):
    cfg = guo_config.load_config()
    parser = argparse.ArgumentParser(prog="normalmap_bake")
    sub = parser.add_subparsers(dest="command", required=True)
    sub.add_parser("count")
    bp = sub.add_parser("bake")
    bp.add_argument("--limit", type=int)
    bp.add_argument("--ids")
    bp.add_argument("--force", action="store_true")
    bp.add_argument("--out")
    vp = sub.add_parser("verify")
    vp.add_argument("--out")
    args = parser.parse_args(argv)

    if args.command == "count":
        print(count_statics(cfg), "statics")
        return 0

    if args.command == "bake":
        root = override_root(args.out)
        statics_dir = root / "Normals" / "Statics"
        land_dir = root / "Normals" / "Land"
        statics_dir.mkdir(parents=True, exist_ok=True)
        land_dir.mkdir(parents=True, exist_ok=True)
        wanted = None
        if args.ids:
            wanted = {int(t, 0) for t in args.ids.replace(",", " ").split()}
        baked = 0
        for gid, w, h, rgba in iter_statics(cfg):
            if wanted and gid not in wanted:
                continue
            if args.limit and baked >= args.limit:
                break
            out_path = statics_dir / f"{gid}.png"
            if out_path.exists() and not args.force:
                continue
            arr = np.frombuffer(rgba, dtype=np.uint8).reshape(h, w, 4)
            nm = nme.estimate(arr)
            out_path.write_bytes(art_png.encode_rgba(w, h, nm.tobytes()))
            baked += 1
            if baked % 50 == 0:
                print(f"  {baked} baked")
        print(f"done: {baked}")
        return 0

    if args.command == "verify":
        result = verify(cfg, out=args.out)
        print("statics dir:", result["dir"])
        print("staged native:", result["staging"])
        for problem in result["problems"]:
            print(f"  - {problem}", file=sys.stderr)
        print(f"checked {result['checked']} normal PNG(s), {result['failures']} failure(s)")
        if not result["checked"] and not result["failures"]:
            print("  (nothing baked yet)")
        return 0 if result["failures"] == 0 else 1

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
