# client.terrain-variants.lab — neural terrain variants

Requires a Debug `GuoLabs=true` build:

```text
dotnet build godot/GUO/GUO.csproj -c Debug -p:GuoLabs=true
```

The contract smoke needs no shard, UO install, GPU or sidecar:

```text
godot-console --headless --path godot/GUO --quit-after 60 res://src/Labs/TerrainVariants/TerrainVariantsProbe.tscn
```

Expected log: `[terrain-variants] PASS`. It proves the off state, MapGen
material ranges, transition ids staying Unknown, the NW N NE W C E SW S SE
layout order, stable FNV-1a keys, 44/64 page cells, the 32-page LRU bound and
the off-state null resolve.

## Fake sidecar HTTP check

The probe has an opt-in HTTP leg so client tests never depend on the Tessa
model training. The fixture returns a fixed red 44x44 PNG for `kind=land` and a
fixed blue 64x64 PNG for `kind=texmap` on any `/api/layout` request:

```powershell
python tools/scenarios/client/terrain_variants_fake_server.py 8767
$env:GUO_TERRAIN_PROBE_SERVER = "http://127.0.0.1:8767"
godot-console --headless --path godot/GUO --quit-after 120 res://src/Labs/TerrainVariants/TerrainVariantsProbe.tscn
Remove-Item Env:GUO_TERRAIN_PROBE_SERVER
```

Expected log: the same `[terrain-variants] PASS`. The probe asserts the decoded
pixels landed in the requested page cells and that both sizes were accepted.
Without `GUO_TERRAIN_PROBE_SERVER` it prints `HTTP check skipped` and still
passes. Save the console log under the evidence run.

## Live acceptance

1. Log into the dev shard with a scratch profile. With the lab off, capture a
   frame and `-uopterrain status`; compare against a default build at the same
   position. Off-state parity is a structural claim until this frame exists.
2. Start the sidecar you are testing:
   `python D:\repos\tessa\scripts\tile_server.py`. Stop it and run
   `-uopterrain on`: surfaces stay native and the journal prints one plain-text
   line naming that command, never a stack trace. Restart it and run
   `-uopterrain retry`.
3. `-uopterrain on`. Grass, dirt, sand, rock, forest, moss, water and snow
   tiles should show page variants. Walk across a material border and confirm
   the 3x3 layout changes the variant family. Confirm picking, movement and
   tiledata names still use the original graphic.
4. Check flat and stretched land: a flat grass tile is 44x44; a stretched wet
   or sloped texmap tile is 64x64 and still meets its neighbours without seams.
   The mesh path and the non-mesh flat path must use the same cell rect.
5. Open Modern Options and run **Labs: Neural terrain variants**; it toggles the
   same state. `-uopterrain status` must show pages and waiting requests.
   `-uopterrain doctor` must name the server and start command.
6. `-uopterrain off`. Native/theme/season art must return within the next chunk
   build; no page lookup or request should remain in `status`. Repeat on/off
   twice. Then close the client and confirm the next session starts off.
7. Theme coexistence: activate a variant-atlas theme over part of the view,
   enable the lab, and confirm theme previews win first, lab cells second, and
   native/season art when the lab is off.
8. Page pressure: walk far enough to request more than 32 layouts. Old pages
   may evict; tiles must fall back to native or refill, never throw. Run
   `-uopterrain retry` and confirm the view recovers.

Save off/on/stretched/theme captures and the console logs under the central GUO
evidence run; never in the checkout. Report live steps as NOT RUN until actually
exercised. Visual quality of the sidecar's model is not an acceptance target
for this client lab.
