"""tools/dlss5_bake tests on synthetic data only (rule 8: no game data in tests).

    python -m pytest tools/dlss5_bake -q

The network is never loaded here: a fake pipeline stands in for it, so the
tests stay fast and need no weights or CUDA.
"""

from __future__ import annotations

import sys
from pathlib import Path
from types import SimpleNamespace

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
import bake as bake_mod  # noqa: E402
import dlss5_engine  # noqa: E402
import verify as verify_mod  # noqa: E402


def sprite(width=5, height=4):
    """An opaque blob on a transparent black background."""
    rgba = np.zeros((height, width, 4), dtype=np.uint8)
    rgba[1:3, 1:4, :3] = (200, 120, 60)
    rgba[1:3, 1:4, 3] = 255
    return rgba


class FakePipeline:
    """Brightens everything; enough to prove the pipeline is applied."""

    def enhance(self, image, **settings):
        assert image.ndim == 3 and image.shape[-1] == 3
        return SimpleNamespace(image=np.clip(image * 0.5 + 0.2, 0.0, 1.0))


def engine_with_fake():
    engine = dlss5_engine.Dlss5Engine(Path("."), Path("weights"))
    engine._pipe = FakePipeline()
    return engine


# --- alpha handling ------------------------------------------------------------------------

def test_transparent_rgb_takes_nearest_opaque_colour():
    rgba = sprite()
    filled = dlss5_engine.fill_transparent_rgb(rgba[..., :3].copy(), rgba[..., 3])
    assert tuple(filled[0, 0]) == (200, 120, 60), "transparent corner borrowed the blob colour"
    assert tuple(filled[3, 4]) == (200, 120, 60)


def test_fully_transparent_sprite_is_left_alone():
    rgba = np.zeros((3, 3, 4), dtype=np.uint8)
    filled = dlss5_engine.fill_transparent_rgb(rgba[..., :3].copy(), rgba[..., 3])
    assert not filled.any()


def test_enhance_keeps_size_and_alpha_byte_identical():
    rgba = sprite()
    out = engine_with_fake().enhance_rgba(rgba)
    assert out.shape == rgba.shape
    assert np.array_equal(out[..., 3], rgba[..., 3])
    assert not np.array_equal(out[..., :3], rgba[..., :3]), "the fake pipeline should change RGB"


# --- PNG round trip ------------------------------------------------------------------------

def test_png_round_trip_preserves_rgba():
    rgba = sprite()
    width, height = rgba.shape[1], rgba.shape[0]
    decoded_w, decoded_h, decoded = art_png.decode_rgba(art_png.encode_rgba(width, height, rgba.tobytes()))
    assert (decoded_w, decoded_h) == (width, height)
    assert decoded == rgba.tobytes()


# --- manifest / resume ---------------------------------------------------------------------

def test_manifest_round_trip(tmp_path):
    path = tmp_path / "manifest.json"
    manifest = {"backend": "dlss5-standalone", "settings": {"profile": "cinematic"}, "statics": {"7": {"native_w": 5}}}
    bake_mod.save_manifest(path, manifest)
    loaded = bake_mod.load_manifest(path)
    assert loaded["statics"]["7"]["native_w"] == 5


def test_should_skip_only_on_matching_source():
    row = {"source_sha256": "abc", "native_w": 5, "native_h": 4}
    assert bake_mod.should_skip(row, "abc", True, 5, 4)
    assert not bake_mod.should_skip(row, "def", True, 5, 4), "changed pixels must re-bake"
    assert not bake_mod.should_skip(row, "abc", False, 5, 4), "missing output must re-bake"
    assert not bake_mod.should_skip(row, "abc", True, 6, 4), "changed size must re-bake"
    assert not bake_mod.should_skip(None, "abc", True, 5, 4)


# --- verify --------------------------------------------------------------------------------

class FakeConfig:
    def __init__(self, build: Path):
        self.build = build


def test_verify_accepts_a_good_bake_and_rejects_alpha_drift(tmp_path):
    cfg = FakeConfig(tmp_path / "build")
    override = tmp_path / "overrides"
    statics = override / "DLSS" / "Statics"
    staging = cfg.build / "dlss5_bake" / "native"
    statics.mkdir(parents=True)
    staging.mkdir(parents=True)

    rgba = sprite()
    width, height = rgba.shape[1], rgba.shape[0]
    staging.joinpath("9.png").write_bytes(art_png.encode_rgba(width, height, rgba.tobytes()))

    good = rgba.copy()
    good[1:3, 1:4, :3] = (230, 150, 90)
    statics.joinpath("9.png").write_bytes(art_png.encode_rgba(width, height, good.tobytes()))

    manifest = {"backend": "dlss5-standalone", "settings": {}, "statics": {"9": {"native_w": width, "native_h": height}}}
    bake_mod.save_manifest(override / "DLSS" / "manifest.json", manifest)

    result = verify_mod.verify(cfg, out=override)
    assert result["failures"] == 0 and result["checked"] == 1

    bad = good.copy()
    bad[0, 0, 3] = 255  # a pixel that should have stayed transparent
    statics.joinpath("9.png").write_bytes(art_png.encode_rgba(width, height, bad.tobytes()))
    result = verify_mod.verify(cfg, out=override)
    assert result["failures"] == 1
    assert "alpha" in result["problems"][0]
