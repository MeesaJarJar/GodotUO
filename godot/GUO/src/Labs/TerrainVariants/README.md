# Neural terrain variants (L4, non-parity)

Owner scope: 2026-11-22 lazy per-tile terrain variants. A local sidecar paints
one small PNG per 3x3 material layout and variant; the client packs those
replies into 4x4 atlas pages and draws the page cell instead of the native land
art. This is an experiment, not a client option or a pack.

Build with `dotnet build godot/GUO/GUO.csproj -c Debug -p:GuoLabs=true`.
Then toggle in game or from the command line:

```text
-uopterrain on       enable for this session
-uopterrain off      restore native/theme/season art
-uopterrain status   page, cell and request counts
-uopterrain gump     toggle the live stats overlay
-uopterrain doctor   server, start command and override settings
-uopterrain retry    drop pages and request everything again
-uopterrain          toggle
```

The same action is registered as **Labs: Neural terrain variants** in Modern
Options. Nothing persists: a new session starts off. Default builds and every
export exclude this code because `src/Labs/**` only compiles with
`GuoLabs=true` in Debug.

## Sidecar and settings

The client only makes loopback HTTP GETs; it never starts a process, loads a
model or touches the GPU. Start the sidecar yourself from the Tessa checkout:

```text
python scripts/tile_server.py
```

The layout-conditioned checkpoint is selected with the sidecar's flags; the
lab's request shape does not change:

```text
python scripts/tile_server.py --ckpt checkpoints/layout/ckpt_005000.pt \
  --layout-prior-scale 3 --layout-softness 4 --layout-steps 20 --cache-tag ft5000_p3_s4
```

With that checkpoint the sidecar reads the nine classes directly and ignores
the lab's `mask_style`/`keep_ratio` hints.

That command is only the doctor's default. Override the address with
`GUO_TERRAIN_VARIANTS_SERVER` (default `http://127.0.0.1:8767`) and the printed
start command with `GUO_TERRAIN_VARIANTS_SERVER_CMD`. Both are read when the lab
is enabled or a request fails, so a launcher, shell or test can set them
without a profile change.

The contract is:

```text
GET /api/layout?layout=<nine comma-separated class ids>&graphic=<ushort>&variant=<0..15>&kind=land|texmap
```

`layout` is the nine material class ids in **NW N NE W C E SW S SE** order
(0 Grass, 1 Dirt, 2 Sand, 3 Stone, 4 Forest, 5 Moss, 6 Water, 7 Snow,
8 Unknown). `kind=land` returns a 44x44 PNG; `kind=texmap` returns a 64x64 PNG.
A differently sized PNG is nearest-neighbour resized to the cell on the main
thread. Non-200 replies are reported once in plain text, never as an exception,
and tiles stay native.

Failure text says:

```text
Neural terrain variants: the sidecar is unreachable at http://127.0.0.1:8767.
Start it with: python scripts/tile_server.py
```

## Materials and tiles

Material tables are copied from MapGen, not invented here:

- `tools/mapgen/MapGen/Data/TileTables.cs` and
  `tools/mapgen/MapGen/presets/tile-tables.default.json`: Grassland, Forest,
  Jungle, Beach/Desert, Snow/Tundra, Mountain/HighMountain, Swamp/Wetland,
  Water/River and Road interior pools.
- `tools/mapgen/MapGen/IR/LandIdClassifier.cs`: the extended sand (0x16-0x1D),
  dirt (0x71-0x78, 0x9E-0xA7, 0x16E-0x172) and forest blend ranges.
- `tools/mapgen/MapGen/presets/transitions.guo.json`: edge/blend families.
  Those ids return **Unknown** so the sidecar does not learn a seam as a whole
  material, except 0x3DEB-0x3DEF, which MapGen's Swamp interior pool includes.

The tiledata name is a fallback only, and only after the transition guard.
It accepts whole words such as grass, dirt, sand, rock/stone, forest/jungle,
swamp/moss/bog, water/wet and snow/ice. `NoName`, transition, blend, edge and
empty names stay Unknown. The classifier never reads graphic art.

## Rendering and cache

`ChunkMesh.CountLand` calls `Ensure` before grouping land by texture. A filled
page cell becomes `land.ThemedVariant`, so the existing theme draw paths bake it
in both the flat and stretched branches. `LandView.DrawFlat` uses the cell's
`Uv`; the mesh uses the same rect. Themes and the lab can coexist: previews win
first, then a filled lab cell, then themed files and seasons. With the lab off
there is no page lookup at all.

One page is 4x4 cells per nine-class layout and facet, per kind. The centre
graphic is deliberately not in the page key: the finetuned sidecar reads the
classes, so every grass/stone/... graphic with the same layout shares one page.
Pages are LRU-bounded to 256 (512 hard ceiling); each page is 176x176 for land
or 256x256 for texmap RGBA. A page with a request in flight is never evicted, and a late reply
for a page that was evicted is dropped instead of recreating it. The request
queue is capped at 512. A variant index is FNV-1a of the tile coordinates
modulo 16, so the same tile keeps its variant while it is on screen. Replies are fetched off the
main thread, decoded and blitted on it by `GameScene.Update`, and the affected
chunks are dirtied before `ThemeManager.Touch()` re-resolves objects. The
waiting dirty list is capped at 4096 unique coordinates per layout cell.

## Stats overlay

`-uopterrain gump` toggles a small Debug-only overlay: state, pages, filled
cells, waiting coordinates, in-flight/queue, HTTP generated/cached counts, the
last request time, the last error, and the sidecar URL. It is a plain
`CanvasLayer` owned by the lab, ignores mouse input, updates four times a
second, and is removed by `-uopterrain off`. It adds no profile field and no
export code.

## Doctor

No extra software is needed for the contract probe: no shard, UO install, GPU
or sidecar. The sidecar itself is Python 3.12 with its own dependencies in the
Tessa checkout.

```text
dotnet build godot/GUO/GUO.csproj -c Debug -p:GuoLabs=true
godot-console --headless --path godot/GUO --quit-after 60 res://src/Labs/TerrainVariants/TerrainVariantsProbe.tscn
```

Expected log: `[terrain-variants] PASS`. If the command or scene class is
missing, the build did not opt in or is not Debug. If the engine or upstream
cannot resolve, run `python tools/worktree_setup/run.py` once, then repeat.
Tick `GuoLabs=true` before `launchers/dev/smoke.bat` or `smoke.sh` to include
this contract.

The probe's HTTP leg is opt-in through `GUO_TERRAIN_PROBE_SERVER`; the scenario
ships a tiny fake server at
`tools/scenarios/client/terrain_variants_fake_server.py` that returns a fixed
red 44x44 PNG for `kind=land` and a fixed blue 64x64 PNG for `kind=texmap`. The
probe checks the decoded pixels in the page cell. This proves the client path
without depending on the Tessa model training.

## Scenario, smoke and evidence

Scenario: `tools/scenarios/client/terrain_variants.md`.

Smoke line: run the probe above; it is the only required check for the off
state, layout and cache contracts. Live on/off frames and sidecar acceptance
are separate scenario steps and must be reported as NOT RUN until exercised.

Save live captures and logs under the central GUO evidence run, never in the
checkout. The fake-server probe output is small enough to keep with that run's
log.

## Known limits

- This is visual state only. Picking, tiledata, seasons, packets, movement,
  light and gameplay keep the original graphic.
- The lab is not included in any export and has no profile persistence, UI
  panel, automatic retry, prefetch or GPU memory accounting.
- Page eviction drops the cache entry but a tile that already drew the cell
  keeps its page texture alive until the runtime releases it; a later mesh
  build restores native art if the page does not come back.
- Neighbours in an unloaded or unstreamed chunk are Unknown. A visible chunk
  edge can therefore ask for a slightly different layout than the same tile
  after more of the map arrives.
- Transition ids are Unknown by design. A custom map whose land ids are not in
  the MapGen tables falls back to exact tiledata names; there is no trained
  material classifier in the client.
- HTTP is loopback plain text, no authentication, no redirects and no proxy.
  Do not point `GUO_TERRAIN_VARIANTS_SERVER` at a remote service.
- The sidecar's model, prompt, training and output quality are outside this
  lab. The client only proves the transport, decode, cache and draw seam.
