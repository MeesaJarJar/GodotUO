"""Every static sprite in the install, decoded exactly as the client's loaders see it.

No decoder of its own: tools/art_extract/art_sources.py already wraps
tools/guo/uoread.py + uoart.py, the readers that mirror ArtLoader. This module
only enumerates the static class and yields native RGBA.
"""

from __future__ import annotations

import sys
from pathlib import Path

TOOLS = Path(__file__).resolve().parent.parent
if str(TOOLS) not in sys.path:
    sys.path.insert(0, str(TOOLS))
if str(TOOLS / "art_extract") not in sys.path:
    sys.path.insert(0, str(TOOLS / "art_extract"))

import art_sources  # noqa: E402


def _static_source(cfg):
    sources = art_sources.open_sources(cfg.client_data, ("static",))
    if not sources:
        raise RuntimeError(f"no static art source in {cfg.client_data}")
    return sources[0]


def iter_statics(cfg):
    """Yield (graphic_id, width, height, rgba_bytes) for every stored static."""
    source = _static_source(cfg)
    for graphic_id in source.ids():
        try:
            image = source.decode(graphic_id)
        except art_sources.Skip:
            continue
        if image is None:
            continue
        width, height, rgba = image
        yield graphic_id, width, height, rgba


def count_statics(cfg) -> int:
    return sum(1 for _ in iter_statics(cfg))
