"""Orchestrates the one-time bake: decode, enhance, write PNGs and the manifest.

Resume is by content: a row is skipped only when the staged native PNG still
hashes to what the row recorded, so a changed install re-bakes the changed
sprite. The manifest lives beside the PNGs but the client never reads it.
"""

from __future__ import annotations

import hashlib
import json
import os
import time
from datetime import datetime, timezone
from pathlib import Path

import numpy as np

import art_png
from art_dump import iter_statics
from dlss5_engine import BACKEND, ENHANCE_SETTINGS, Dlss5Engine, doctor, resolve_dlss_paths


def override_root(explicit: str | Path | None = None) -> Path:
    """Same resolution as ArtLoader.OverrideDir(): env, else the per-user folder."""
    if explicit:
        return Path(explicit).expanduser()
    env = os.environ.get("GUO_ART_OVERRIDE")
    if env:
        return Path(env).expanduser()
    if os.name == "nt":
        appdata = os.environ.get("APPDATA")
        if appdata:
            return Path(appdata) / "GUO" / "overrides"
    base = os.environ.get("XDG_CONFIG_HOME") or str(Path.home() / ".config")
    return Path(base) / "GUO" / "overrides"


def manifest_settings() -> dict:
    return {"backend": BACKEND, **ENHANCE_SETTINGS}


def load_manifest(path: Path) -> dict:
    if not path.is_file():
        return {"backend": BACKEND, "settings": manifest_settings(), "statics": {}}
    with path.open("r", encoding="utf-8") as handle:
        data = json.load(handle)
    if not isinstance(data, dict):
        raise ValueError(f"{path} is not a manifest object")
    data.setdefault("backend", BACKEND)
    data.setdefault("settings", manifest_settings())
    data.setdefault("statics", {})
    return data


def save_manifest(path: Path, manifest: dict) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    tmp = path.with_suffix(path.suffix + ".tmp")
    with tmp.open("w", encoding="utf-8") as handle:
        json.dump(manifest, handle, indent=2, sort_keys=True)
        handle.write("\n")
    tmp.replace(path)


def source_sha(rgba: bytes) -> str:
    return hashlib.sha256(rgba).hexdigest()


def should_skip(row: dict | None, src_sha: str, baked_exists: bool, width: int, height: int) -> bool:
    """A row is reusable only when the same native pixels produced it."""
    if not row or not baked_exists:
        return False
    return (
        row.get("source_sha256") == src_sha
        and row.get("native_w") == width
        and row.get("native_h") == height
    )


def _mean_abs_delta(native: np.ndarray, baked: np.ndarray) -> float:
    a = native[..., :3].astype(np.float32)
    b = baked[..., :3].astype(np.float32)
    return float(np.mean(np.abs(a - b)))


def bake(
    cfg,
    *,
    limit: int | None = None,
    ids: list[int] | None = None,
    force: bool = False,
    out: str | Path | None = None,
    device: str = "cuda",
    weights: str | Path | None = None,
    src: str | Path | None = None,
    quiet: bool = False,
) -> dict:
    problems = doctor(cfg)
    if problems:
        raise SystemExit("cannot bake:\n  - " + "\n  - ".join(problems))

    resolved_src, resolved_weights = resolve_dlss_paths(cfg)
    if src:
        resolved_src = Path(src).expanduser()
        if not weights:
            resolved_weights = resolved_src / "dlss5-standalone" / "weights" / "dlssnr-weights-logical.safetensors"
    if weights:
        resolved_weights = Path(weights).expanduser()

    root = override_root(out)
    statics_dir = root / "DLSS" / "Statics"
    statics_dir.mkdir(parents=True, exist_ok=True)
    staging = cfg.build / "dlss5_bake" / "native"
    staging.mkdir(parents=True, exist_ok=True)
    manifest_path = root / "DLSS" / "manifest.json"
    manifest = load_manifest(manifest_path)
    manifest["backend"] = BACKEND
    manifest["settings"] = manifest_settings()
    rows = manifest["statics"]

    wanted = set(ids) if ids else None
    engine = Dlss5Engine(resolved_src, resolved_weights, device=device)
    processed = skipped = failed = 0
    started = time.time()

    for graphic_id, width, height, rgba in iter_statics(cfg):
        if wanted is not None and graphic_id not in wanted:
            continue
        if limit is not None and processed + skipped >= limit:
            break

        native_path = staging / f"{graphic_id}.png"
        digest = source_sha(rgba)
        baked_path = statics_dir / f"{graphic_id}.png"
        row = rows.get(str(graphic_id))
        if not force and should_skip(row, digest, baked_path.is_file(), width, height):
            skipped += 1
            continue

        if force or not native_path.is_file():
            native_path.write_bytes(art_png.encode_rgba(width, height, rgba))

        native = np.frombuffer(rgba, dtype=np.uint8).reshape(height, width, 4)
        try:
            baked = engine.enhance_rgba(native)
        except Exception as error:  # one bad sprite must not stop the run
            failed += 1
            if not quiet:
                print(f"  ! {graphic_id}: {error}")
            continue

        if not np.array_equal(baked[..., 3], native[..., 3]):
            failed += 1
            if not quiet:
                print(f"  ! {graphic_id}: alpha changed, refusing to write")
            continue
        if baked.shape[:2] != (height, width):
            failed += 1
            if not quiet:
                print(f"  ! {graphic_id}: {baked.shape[1]}x{baked.shape[0]} != {width}x{height}")
            continue

        baked_path.write_bytes(art_png.encode_rgba(width, height, baked.tobytes()))
        rows[str(graphic_id)] = {
            "native_w": width,
            "native_h": height,
            "dlss_w": width,
            "dlss_h": height,
            "sha256": hashlib.sha256(baked_path.read_bytes()).hexdigest(),
            "source_sha256": digest,
            "mean_abs_delta": round(_mean_abs_delta(native, baked), 4),
            "created_utc": datetime.now(timezone.utc).isoformat(timespec="seconds"),
        }
        processed += 1

        if processed % 25 == 0:
            elapsed = time.time() - started
            rate = processed / elapsed if elapsed > 0 else 0.0
            save_manifest(manifest_path, manifest)
            if not quiet:
                print(f"  {processed} baked, {skipped} reused, {failed} failed  ({rate:.1f}/s)")

    save_manifest(manifest_path, manifest)
    elapsed = time.time() - started
    return {
        "baked": processed,
        "reused": skipped,
        "failed": failed,
        "seconds": round(elapsed, 1),
        "manifest": str(manifest_path),
        "statics_dir": str(statics_dir),
        "settings": manifest_settings(),
    }
