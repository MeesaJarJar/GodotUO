# tools/moge — MoGe geometry for sprites and tiles

Runs Microsoft **MoGe** (monocular geometry estimation, pip-installed, nothing
vendored) over the client's own art, offline. Two outputs:

- `moge_normals.py` — tangent-space normal maps for statics and land, written
  to `<override>/Normals/Statics/<id>.png` and `<override>/Normals/Land/<id>.png`,
  where `ArtLoader` already looks. `--single FILE --out FILE`, `--ids 0x1117,4375`
  or `--limit N`.
- `moge_to_ply.py` — the same depth as a PLY/point cloud, for the editor's MoGe
  panel (`GUO.Comfy.ComfyClient`, `#if TOOLS`).

Offline only: `NormalWorker` shells out to it on a desktop, and browsers cannot
run it at all (no process, no Python). The canvas path derives its relief in the
shader instead (`Profile.CanvasArtNormals`).

Normal encoding is OpenGL tangent space, Y up (R = X, G = Y, B = Z, 128 = 0),
alpha copied byte-for-byte from the source sprite, native W×H.
