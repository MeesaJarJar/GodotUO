"""Sobel-based normal estimator for pixel art (v0 backend).

No ML, no external deps beyond numpy + Pillow. Quality is limited on
flat-shaded sprites; intended to prove the client seam. A MoGe2 backend
would replace `estimate()` with a depth model.
"""

from __future__ import annotations

import numpy as np


def _luminance(rgba: np.ndarray) -> np.ndarray:
    rgb = rgba[..., :3].astype(np.float32)
    return 0.2126 * rgb[..., 0] + 0.7152 * rgb[..., 1] + 0.0722 * rgb[..., 2]


def estimate(rgba: np.ndarray, strength: float = 1.0) -> np.ndarray:
    """RGBA uint8 HxWx4 in, RGBA uint8 HxWx4 out (RGB=normal, A=source alpha).

    Uses a Sobel gradient on luminance. Transparent texels get a flat
    (128,128,255) normal so they don't perturb lighting.
    """
    rgba = np.asarray(rgba, dtype=np.uint8)
    h, w = rgba.shape[:2]
    alpha = rgba[..., 3]
    lum = _luminance(rgba)

    # Sobel kernels
    kx = np.array([[-1, 0, 1], [-2, 0, 2], [-1, 0, 1]], dtype=np.float32)
    ky = np.array([[-1, -2, -1], [0, 0, 0], [1, 2, 1]], dtype=np.float32)

    # Pad luminance to handle borders
    padded = np.pad(lum, 1, mode="edge")
    gx = (kx[0, 0] * padded[:-2, :-2] + kx[0, 1] * padded[:-2, 1:-1] + kx[0, 2] * padded[:-2, 2:]
          + kx[1, 0] * padded[1:-1, :-2] + kx[1, 1] * padded[1:-1, 1:-1] + kx[1, 2] * padded[1:-1, 2:]
          + kx[2, 0] * padded[2:, :-2] + kx[2, 1] * padded[2:, 1:-1] + kx[2, 2] * padded[2:, 2:])
    gy = (ky[0, 0] * padded[:-2, :-2] + ky[0, 1] * padded[:-2, 1:-1] + ky[0, 2] * padded[:-2, 2:]
          + ky[1, 0] * padded[1:-1, :-2] + ky[1, 1] * padded[1:-1, 1:-1] + ky[1, 2] * padded[1:-1, 2:]
          + ky[2, 0] * padded[2:, :-2] + ky[2, 1] * padded[2:, 1:-1] + ky[2, 2] * padded[2:, 2:])

    gx *= strength
    gy *= strength

    # Normal = (-gx, -gy, 1) normalized
    nz = np.ones_like(gx)
    length = np.sqrt(gx * gx + gy * gy + nz * nz)
    nx = (-gx) / length
    ny = (-gy) / length
    nz = nz / length

    out = np.zeros((h, w, 4), dtype=np.uint8)
    out[..., 0] = np.clip((nx * 0.5 + 0.5) * 255, 0, 255).astype(np.uint8)
    out[..., 1] = np.clip((ny * 0.5 + 0.5) * 255, 0, 255).astype(np.uint8)
    out[..., 2] = np.clip((nz * 0.5 + 0.5) * 255, 0, 255).astype(np.uint8)
    out[..., 3] = alpha

    # Flat normal for transparent texels
    out[alpha == 0] = (128, 128, 255, 0)
    return out