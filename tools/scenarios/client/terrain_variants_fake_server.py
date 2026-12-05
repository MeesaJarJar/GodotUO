"""Fixed-PNG fake sidecar for the client.terrain-variants.lab scenario.

Serves any GET /api/layout with a solid red 44x44 PNG for kind=land and a solid
blue 64x64 PNG for kind=texmap. It has no model, GPU or third-party dependency
and exists only so the client HTTP/decode/blit path can be tested without the
Tessa tile server or its training state.

    python tools/scenarios/client/terrain_variants_fake_server.py 8767
    $env:GUO_TERRAIN_PROBE_SERVER = "http://127.0.0.1:8767"
"""
import struct
import sys
import zlib
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import parse_qs, urlparse


def _chunk(kind, data):
    return struct.pack(">I", len(data)) + kind + data + struct.pack(
        ">I", zlib.crc32(kind + data) & 0xFFFFFFFF
    )


def _png(size, rgba):
    raw = b"".join(b"\x00" + bytes(rgba) * size for _ in range(size))
    return (
        b"\x89PNG\r\n\x1a\n"
        + _chunk(b"IHDR", struct.pack(">IIBBBBB", size, size, 8, 6, 0, 0, 0))
        + _chunk(b"IDAT", zlib.compress(raw, 9))
        + _chunk(b"IEND", b"")
    )


LAND = _png(44, (255, 0, 0, 255))
TEXMAP = _png(64, (0, 0, 255, 255))


def _valid(query):
    """Mirror the real sidecar's layout contract so the probe catches drift."""
    try:
        layout = [int(v) for v in query.get("layout", [""])[0].split(",")]
        graphic = int(query.get("graphic", [""])[0], 0)
        variant = int(query.get("variant", ["0"])[0])
        kind = query.get("kind", ["land"])[0]
    except (TypeError, ValueError):
        return False
    if len(layout) != 9 or any(v < 0 or v > 8 for v in layout):
        return False
    if graphic < 0 or graphic > 0xFFFF or not 0 <= variant < 16:
        return False
    if kind not in ("land", "texmap"):
        return False
    if "mask_style" in query and query["mask_style"][0] not in ("hard", "organic", "soft"):
        return False
    if "keep_ratio" in query:
        try:
            ratio = float(query["keep_ratio"][0])
        except ValueError:
            return False
        if not 0.15 <= ratio <= 0.65:
            return False
    return True


class Handler(BaseHTTPRequestHandler):
    def do_GET(self):
        target = urlparse(self.path)
        query = parse_qs(target.query)
        if target.path != "/api/layout":
            self.send_error(404)
            return
        if not _valid(query):
            self.send_error(400, "bad layout contract")
            return

        body = TEXMAP if query.get("kind", ["land"])[0] == "texmap" else LAND
        self.send_response(200)
        self.send_header("Content-Type", "image/png")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def log_message(self, fmt, *args):
        pass


if __name__ == "__main__":
    port = int(sys.argv[1]) if len(sys.argv) > 1 else 8767
    print(f"terrain fake sidecar listening on 127.0.0.1:{port}", flush=True)
    ThreadingHTTPServer(("127.0.0.1", port), Handler).serve_forever()
