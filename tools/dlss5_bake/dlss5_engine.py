"""Thin wrapper around the local DLSS5 network, offline only.

The client never runs this. `bake.py` loads the model once, feeds it native-size
static sprites and gets enhanced RGB back; this module re-attaches the sprite's
original 8-bit alpha so the PNG stays a keyed UO sprite instead of a rectangle.

The network itself lives in the user's own copy of comfyui-dlss5-pre-rtx and
its proprietary weights stay there: nothing here copies, downloads or commits
them (AGENTS.md rule 8).
"""

from __future__ import annotations

import os
import sys
from pathlib import Path

# The captured A/B profile the owner approved: cinematic style, full strength,
# no extra knobs. Kept as the single source of truth for the manifest too.
ENHANCE_SETTINGS = {
    "profile": "cinematic",
    "intensity": 1.0,
    "detail_strength": 1.0,
    "colour_strength": 1.0,
    "detail_radius": 4.0,
    "frame_index": 0,
    "processing_scale": 1.0,
}

BACKEND = "dlss5-standalone"
DEFAULT_WEIGHTS_REL = Path("dlss5-standalone") / "weights" / "dlssnr-weights-logical.safetensors"


def _setting(cfg, key: str) -> str:
    """Environment first, then the launcher .bat files, exactly as common.bat does."""
    value = os.environ.get(key)
    if value:
        return value
    try:
        from guo import config as guo_config

        return guo_config.launcher_settings(cfg.root).get(key, "") or ""
    except Exception:
        return ""


def resolve_dlss_paths(cfg) -> tuple[Path | None, Path | None]:
    """(folder holding comfyui-dlss5-pre-rtx, weights file). Either may be None."""
    src = _setting(cfg, "UO_DLSS_SRC")
    weights = _setting(cfg, "UO_DLSS_WEIGHTS")
    src_path = Path(src).expanduser() if src else None
    weights_path = Path(weights).expanduser() if weights else None
    if weights_path is None and src_path is not None:
        weights_path = src_path / DEFAULT_WEIGHTS_REL
    return src_path, weights_path


def doctor(cfg) -> list[str]:
    """Everything that would stop a bake, as human sentences (never an exception)."""
    problems: list[str] = []
    src, weights = resolve_dlss_paths(cfg)
    if src is None:
        problems.append(
            "UO_DLSS_SRC is not set. Put the folder that holds comfyui-dlss5-pre-rtx "
            "and dlss5-standalone in launchers/_shared/config.local.bat "
            "(or the environment)."
        )
    elif not (src / "comfyui-dlss5-pre-rtx" / "dlss5" / "pipeline.py").is_file():
        problems.append(
            f"UO_DLSS_SRC={src} does not look like the DLSS5 source folder "
            "(no comfyui-dlss5-pre-rtx/dlss5/pipeline.py)."
        )
    if weights is None:
        problems.append(
            "UO_DLSS_WEIGHTS is not set and cannot be derived from UO_DLSS_SRC. "
            "Point it at dlssnr-weights-logical.safetensors."
        )
    elif not weights.is_file():
        problems.append(f"DLSS5 weights not found: {weights}")
    return problems


def _resize_rgb(rgb, width: int, height: int):
    """Last-resort resize if the network ever returns another extent (it should not)."""
    import numpy as np
    from PIL import Image

    image = Image.fromarray((np.clip(rgb, 0.0, 1.0) * 255.0).astype(np.uint8), "RGB")
    image = image.resize((width, height), Image.NEAREST)
    return np.asarray(image, dtype=np.float32) / 255.0


def _dilate_fill(rgb, opaque):
    """Nearest-opaque fill without scipy: grow the known edge one ring per pass."""
    import numpy as np

    out = rgb.copy()
    filled = opaque.copy()
    height, width = filled.shape
    while not filled.all():
        acc = np.zeros((height, width, 3), dtype=np.float64)
        count = np.zeros((height, width), dtype=np.float64)
        for dy, dx in ((-1, 0), (1, 0), (0, -1), (0, 1), (-1, -1), (-1, 1), (1, -1), (1, 1)):
            shifted_rgb = np.roll(np.roll(out, dy, axis=0), dx, axis=1)
            shifted_mask = np.roll(np.roll(filled, dy, axis=0), dx, axis=1)
            if dy > 0:
                shifted_mask[:dy, :] = False
            elif dy < 0:
                shifted_mask[dy:, :] = False
            if dx > 0:
                shifted_mask[:, :dx] = False
            elif dx < 0:
                shifted_mask[:, dx:] = False
            acc[shifted_mask] += shifted_rgb[shifted_mask]
            count[shifted_mask] += 1.0
        newly = (~filled) & (count > 0)
        if not newly.any():
            break
        out[newly] = (acc[newly] / count[newly][:, None]).astype(np.uint8)
        filled |= newly
    return out


def fill_transparent_rgb(rgb, alpha):
    """Replace the RGB of every transparent pixel with the nearest opaque pixel's.

    Transparent UO pixels are black. Feeding that black to the network produces
    dark halos around the sprite, so the colour is borrowed from the nearest
    opaque neighbour first; the alpha is put back afterwards.
    """
    import numpy as np

    rgb = np.asarray(rgb, dtype=np.uint8)
    opaque = np.asarray(alpha) > 0
    if opaque.all() or not opaque.any():
        return rgb
    try:
        from scipy.ndimage import distance_transform_edt

        indices = distance_transform_edt(~opaque, return_distances=False, return_indices=True)
        return rgb[tuple(indices)]
    except Exception:
        return _dilate_fill(rgb, opaque)


class Dlss5Engine:
    """One loaded pipeline, reused for the whole run (loading is the slow part)."""

    def __init__(self, src: Path, weights: Path, device: str = "cuda", precision: str = "fast"):
        self.src = Path(src)
        self.weights = Path(weights)
        self.device = device
        self.precision = precision
        self._pipe = None

    def load(self):
        if self._pipe is not None:
            return self._pipe
        source_root = str(self.src / "comfyui-dlss5-pre-rtx")
        if source_root not in sys.path:
            sys.path.insert(0, source_root)
        from dlss5.pipeline import NeuralRenderingPipeline  # noqa: E402  (heavy, lazy)

        self._pipe = NeuralRenderingPipeline.from_safetensors(
            str(self.weights), device=self.device, precision=self.precision
        )
        return self._pipe

    def enhance_rgba(self, rgba):
        """RGBA uint8 HxWx4 in, RGBA uint8 HxWx4 out, same size, alpha byte-identical."""
        import numpy as np

        rgba = np.asarray(rgba, dtype=np.uint8)
        if rgba.ndim != 3 or rgba.shape[-1] != 4:
            raise ValueError("rgba must be HxWx4")
        height, width = rgba.shape[:2]
        alpha = rgba[..., 3].copy()
        filled = fill_transparent_rgb(rgba[..., :3].copy(), alpha)
        source = filled.astype(np.float32) / 255.0
        result = self.load().enhance(source, **ENHANCE_SETTINGS)
        out = np.clip(np.asarray(result.image, dtype=np.float32), 0.0, 1.0)
        if out.shape[:2] != (height, width):
            out = _resize_rgb(out, width, height)
        out8 = np.clip(np.rint(out * 255.0), 0, 255).astype(np.uint8)
        return np.dstack([out8, alpha])
