#!/usr/bin/env python3
"""MoGe depth/normal bake for GUO static art and land tiles.

Runs Microsoft MoGe (monocular geometry estimation) on a sprite and writes a
tangent-space normal-map PNG next to the client override folder:

    <override_root>/Normals/Statics/<decimal id>.png
    <override_root>/Normals/Land/<decimal id>.png

Normal encoding (OpenGL tangent space, Y up): R = X, G = Y, B = Z, 128 = 0.
Alpha is copied byte-for-byte from the source sprite. Native WxH.

    python tools\\moge\\moge_normals.py --single sprite.png --out out.png
    python tools\\moge\\moge_normals.py --ids 0x1117,4375
    python tools\\moge\\moge_normals.py --limit 10

Offline only. MoGe is pip-installed (see tools/moge/moge_to_ply.py); nothing is
vendored and no game data is committed.
"""

from __future__ import annotations

import argparse
import importlib.util
import sys
import time
from pathlib import Path

HERE = Path(__file__).resolve().parent
TOOLS = HERE.parent
if str(TOOLS) not in sys.path:
    sys.path.insert(0, str(TOOLS))
if str(TOOLS / "art_extract") not in sys.path:
    sys.path.insert(0, str(TOOLS / "art_extract"))
if str(TOOLS / "dlss5_bake") not in sys.path:
    sys.path.insert(0, str(TOOLS / "dlss5_bake"))


def _load_moge():
    spec = importlib.util.spec_from_file_location("moge_to_ply", HERE / "moge_to_ply.py")
    mod = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    return mod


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


def _normal_to_png(normal, width, height, alpha_rgba):
    """normal: HxWx3 float (camera space, y down). Returns RGBA uint8 HxWx4."""
    import numpy as np
    from PIL import Image

    # Resize to native if the inference resolution differs.
    if normal.shape[0] != height or normal.shape[1] != width:
        img = Image.fromarray(normal.astype(np.float32), "RGB")
        img = img.resize((width, height), Image.BILINEAR)
        normal = np.asarray(img, dtype=np.float32)

    # Camera space (x right, y down, z forward) -> tangent space (y up).
    nx = normal[..., 0]
    ny = -normal[..., 1]
    nz = normal[..., 2]
    length = np.sqrt(nx * nx + ny * ny + nz * nz) + 1e-8
    nx /= length
    ny /= length
    nz /= length

    out = np.zeros((height, width, 4), dtype=np.uint8)
    out[..., 0] = np.clip(np.rint((nx * 0.5 + 0.5) * 255.0), 0, 255).astype(np.uint8)
    out[..., 1] = np.clip(np.rint((ny * 0.5 + 0.5) * 255.0), 0, 255).astype(np.uint8)
    out[..., 2] = np.clip(np.rint((nz * 0.5 + 0.5) * 255.0), 0, 255).astype(np.uint8)
    out[..., 3] = alpha_rgba
    out[alpha_rgba == 0] = (128, 128, 255, 0)
    return out


def bake_one(moge, rgba, model_id, device, size, resolution_level, refine_steps, fp16, timeout):
    """rgba: HxWx4 uint8. Returns RGBA normal map HxWx4 uint8."""
    import numpy as np

    height, width = rgba.shape[:2]
    rgb01 = rgba[..., :3].astype(np.float32) / 255.0
    deadline = time.time() + timeout
    # run_infer takes an (H,W,3) float array and re-sizes internally? It shapes
    # to (3,H,W); load_image handles sizing. For a raw array we run at native.
    points, mask, out = moge.run_infer(
        rgb01, model_id, device, fp16, resolution_level, refine_steps, deadline
    )
    normal = out.get("normal")
    if normal is None:
        # MoGe v2 has no normal channel: derive one from the point map.
        points = out.get("points")
        if points is None:
            raise RuntimeError("MoGe output has neither 'normal' nor 'points'")
        if hasattr(points, "detach"):
            points = points.detach().float().cpu().numpy()
        if points.ndim == 4:
            points = points[0]
        normal = _normals_from_points(points)
    else:
        if hasattr(normal, "detach"):
            normal = normal.detach().float().cpu().numpy()
        if normal.ndim == 4:
            normal = normal[0]
    return _normal_to_png(normal, width, height, rgba[..., 3].copy())


def _normals_from_points(points):
    """Camera-space normals from a point map via neighbour cross products."""
    import numpy as np

    p = points.astype(np.float32)
    dx = np.zeros_like(p)
    dy = np.zeros_like(p)
    dx[:, 1:-1] = p[:, 2:] - p[:, :-2]
    dy[1:-1, :] = p[2:, :] - p[:-2, :]
    n = np.cross(dx, dy)
    length = np.linalg.norm(n, axis=-1, keepdims=True) + 1e-8
    return n / length


def main(argv=None):
    import numpy as np
    from PIL import Image

    ap = argparse.ArgumentParser(prog="moge_normals")
    ap.add_argument("--single", help="one source PNG (writes --out or beside it)")
    ap.add_argument("--out", help="output PNG for --single")
    ap.add_argument("--ids", help="comma/space separated static ids (hex or decimal)")
    ap.add_argument("--limit", type=int)
    ap.add_argument("--out-root", help="override root")
    ap.add_argument("--model", default=None)
    ap.add_argument("--device", default="cuda")
    ap.add_argument("--size", type=int, default=256)
    ap.add_argument("--resolution-level", type=int, default=9)
    ap.add_argument("--refine-steps", type=int, default=None)
    ap.add_argument("--no-fp16", action="store_true")
    ap.add_argument("--timeout", type=int, default=600)
    args = ap.parse_args(argv)

    moge = _load_moge()
    model_id = moge.resolve_model(args.model)
    refine_steps = moge.resolve_refine_steps(args.refine_steps, False)
    fp16 = not args.no_fp16

    if args.single:
        rgba = np.asarray(Image.open(args.single).convert("RGBA"), dtype=np.uint8)
        nm = bake_one(moge, rgba, model_id, args.device, args.size,
                      args.resolution_level, refine_steps, fp16, args.timeout)
        dst = Path(args.out) if args.out else Path(args.single).with_name(Path(args.single).stem + "_normal.png")
        Image.fromarray(nm, "RGBA").save(dst, "PNG")
        print(f"[moge-normals] wrote {dst}")
        return 0

    # Static sweep from the UO install.
    from guo import config as guo_config
    from art_dump import iter_statics

    cfg = guo_config.load_config()
    root = override_root(args.out_root)
    dst_dir = root / "Normals" / "Statics"
    dst_dir.mkdir(parents=True, exist_ok=True)
    wanted = None
    if args.ids:
        wanted = {int(t, 0) for t in args.ids.replace(",", " ").split()}

    baked = 0
    for gid, w, h, rgba_bytes in iter_statics(cfg):
        if wanted and gid not in wanted:
            continue
        if args.limit and baked >= args.limit:
            break
        dst = dst_dir / f"{gid}.png"
        if dst.exists():
            continue
        rgba = np.frombuffer(rgba_bytes, dtype=np.uint8).reshape(h, w, 4)
        try:
            nm = bake_one(moge, rgba, model_id, args.device, args.size,
                          args.resolution_level, refine_steps, fp16, args.timeout)
            Image.fromarray(nm, "RGBA").save(dst, "PNG")
            baked += 1
            if baked % 5 == 0:
                print(f"[moge-normals] {baked} baked")
        except Exception as ex:
            print(f"[moge-normals] {gid} failed: {type(ex).__name__}: {ex}")
    print(f"[moge-normals] done: {baked}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
