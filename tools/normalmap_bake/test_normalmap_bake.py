"""tools/normalmap_bake tests on synthetic data only (rule 8: no game data in tests).

    python -m pytest tools/normalmap_bake -q

The estimator and the PNG round trip are fed hand-built arrays, and verify
runs against a temporary override folder. Nothing is read from the install.
"""

from __future__ import annotations

import importlib.util
import sys
from pathlib import Path

import numpy as np
import pytest

HERE = Path(__file__).resolve().parent
TOOLS = HERE.parent
if str(HERE) not in sys.path:
    sys.path.insert(0, str(HERE))
if str(TOOLS) not in sys.path:
    sys.path.insert(0, str(TOOLS))
if str(TOOLS / "art_extract") not in sys.path:
    sys.path.insert(0, str(TOOLS / "art_extract"))

import art_png  # noqa: E402
import normalmap_engine as nme  # noqa: E402

# Loaded by path: tools/art_extract/run.py is also importable as `run` and would win on sys.path.
_spec = importlib.util.spec_from_file_location("normalmap_bake_run", HERE / "run.py")
cli = importlib.util.module_from_spec(_spec)
sys.modules["normalmap_bake_run"] = cli
_spec.loader.exec_module(cli)


def sprite(width=6, height=4):
    """An opaque block on the left over transparent texels on the right."""
    rgba = np.zeros((height, width, 4), dtype=np.uint8)
    rgba[:, : width // 2, :3] = (40, 80, 200)
    rgba[:, : width // 2, 3] = 255
    return rgba


def bright_edge(width=6, height=4):
    """Dark on the left, bright on the right, fully opaque."""
    rgba = np.zeros((height, width, 4), dtype=np.uint8)
    rgba[:, : width // 2, :3] = 20
    rgba[:, width // 2 :, :3] = 240
    rgba[..., 3] = 255
    return rgba


def flat_normal(rgba):
    """A constant (128,128,255) map carrying the source alpha."""
    out = np.empty_like(rgba)
    out[..., :3] = (128, 128, 255)
    out[..., 3] = rgba[..., 3]
    return out


# --- the estimator --------------------------------------------------------------------------

def test_estimate_keeps_size_and_alpha_byte_identical():
    rgba = sprite()
    out = nme.estimate(rgba)
    assert out.shape == rgba.shape and out.dtype == np.uint8
    assert np.array_equal(out[..., 3], rgba[..., 3])


def test_fully_transparent_texels_get_the_flat_normal():
    rgba = sprite()
    out = nme.estimate(rgba)
    transparent = rgba[..., 3] == 0
    assert transparent.any()
    assert np.all(out[transparent][:, :3] == (128, 128, 255))
    assert np.all(out[transparent][:, 3] == 0)


def test_bright_edge_produces_a_non_flat_normal():
    out = nme.estimate(bright_edge())
    rgb = out[..., :3].reshape(-1, 3)
    assert not np.all(rgb == rgb[0]), "a luminance edge must bend the normal"
    assert np.any(np.abs(rgb[:, :2].astype(np.int16) - 128) > 8), "the edge texels are still flat"


# --- PNG round trip -------------------------------------------------------------------------

def test_png_round_trip_preserves_the_baked_normal():
    rgba = bright_edge()
    out = nme.estimate(rgba)
    width, height = out.shape[1], out.shape[0]
    decoded_w, decoded_h, decoded = art_png.decode_rgba(art_png.encode_rgba(width, height, out.tobytes()))
    assert (decoded_w, decoded_h) == (width, height)
    assert decoded == out.tobytes()


# --- verify --------------------------------------------------------------------------------

class FakeConfig:
    def __init__(self, build: Path):
        self.build = build


def stage(tmp_path):
    cfg = FakeConfig(tmp_path / "build")
    override = tmp_path / "overrides"
    statics = override / "Normals" / "Statics"
    staging = cfg.build / "dlss5_bake" / "native"
    statics.mkdir(parents=True)
    staging.mkdir(parents=True)
    return cfg, override, statics, staging


def write_png(folder: Path, name: str, rgba: np.ndarray) -> None:
    height, width = rgba.shape[:2]
    folder.joinpath(f"{name}.png").write_bytes(art_png.encode_rgba(width, height, rgba.tobytes()))


def test_verify_accepts_a_good_bake(tmp_path):
    cfg, override, statics, staging = stage(tmp_path)
    native = bright_edge()
    write_png(staging, "9", native)
    write_png(statics, "9", nme.estimate(native))

    result = cli.verify(cfg, out=override)
    assert result["checked"] == 1
    assert result["failures"] == 0
    assert result["problems"] == []


def test_verify_names_alpha_drift_a_flat_map_a_size_change_and_a_missing_native(tmp_path):
    cfg, override, statics, staging = stage(tmp_path)
    native = bright_edge()

    # 9: good
    write_png(staging, "9", native)
    write_png(statics, "9", nme.estimate(native))

    # 10: alpha drift (an opaque texel where the native sprite is transparent)
    transparent_native = sprite()
    write_png(staging, "10", transparent_native)
    drifted = nme.estimate(transparent_native)
    drifted[0, -1, 3] = 255
    write_png(statics, "10", drifted)

    # 11: a constant map that carries the right alpha but perturbs nothing
    write_png(staging, "11", native)
    write_png(statics, "11", flat_normal(native))

    # 12: a different size from the native sprite
    write_png(staging, "12", native)
    write_png(statics, "12", nme.estimate(native)[:-1, :-1])

    # 13: baked with no staged native to compare against
    write_png(statics, "13", nme.estimate(native))

    result = cli.verify(cfg, out=override)
    text = "\n".join(result["problems"])
    assert result["checked"] == 4
    assert result["failures"] == 4
    assert "10: alpha differs from native" in text
    assert "11: normal map is flat" in text
    assert "12: 5x3 != native 6x4" in text
    assert "13: staged native PNG missing" in text


def test_cli_verify_exits_zero_on_a_good_bake_and_one_on_a_bad_one(tmp_path, monkeypatch, capsys):
    cfg, override, statics, staging = stage(tmp_path)
    native = bright_edge()
    write_png(staging, "9", native)
    write_png(statics, "9", nme.estimate(native))
    monkeypatch.setattr(cli.guo_config, "load_config", lambda *args, **kwargs: cfg)

    assert cli.main(["verify", "--out", str(override)]) == 0
    assert "checked 1 normal PNG(s), 0 failure(s)" in capsys.readouterr().out

    write_png(statics, "9", flat_normal(native))
    assert cli.main(["verify", "--out", str(override)]) == 1
    assert "normal map is flat" in capsys.readouterr().err
