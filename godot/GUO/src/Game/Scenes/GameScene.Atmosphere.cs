// SPDX-License-Identifier: BSD-2-Clause
// PORT DEVIATION (GUO): parallel Atmosphere layer (depth/light-aware motes and
// ground mist). Draws alongside, never replacing, UO+ AmbientParticles.
using System;
using GUO.Configuration;
using GUO.Game.GameObjects;
using GUO.Game.Map;
using GUO.Renderer;
using GUO.Renderer.Atmosphere;
using GUO.Renderer.Lights;

namespace GUO.Game.Scenes;

internal partial class GameScene
{
    private Atmosphere _atmosphere;

    private void ResetAtmosphere()
    {
        _atmosphere?.Dispose();
        _atmosphere = null;
    }

    private void DrawAtmosphere(UltimaBatcher2D batcher)
    {
        // PORT DEVIATION (GUO): -profile readout. The split is reset here and
        // read by the profile gump; the counters are published after the walk
        // even when it stopped early on a full budget. The layer keeps no
        // particle state, so a particle cannot outlive the frame: live equals
        // spawned and expired stays 0.
        Atmosphere.EmitMs = Atmosphere.UpdateMs = Atmosphere.SubmitMs = 0;
        Atmosphere.Live = Atmosphere.Spawned = Atmosphere.Expired = 0;
        if (DrawAtmosphereCore(batcher))
        {
            Atmosphere.Spawned = _atmosphere?.Emitted ?? 0;
            Atmosphere.Live = Atmosphere.Spawned;
        }
    }

    /// <summary>True when the layer ran this frame, so the counts are this frame's.</summary>
    private static string _lastAtmosphereKey = string.Empty;

    private bool DrawAtmosphereCore(UltimaBatcher2D batcher)
    {
        var profile = ProfileManager.CurrentProfile;
        if (!Atmosphere.Enabled(profile))
        {
            if (_atmosphere != null) ResetAtmosphere();
            return false;
        }
        if (!_world.InGame || _world.Player.IsDead) return false;

        using var atmosphereTiming = new PerfStages.Scope(PerfStages.Stage.Atmosphere);
        _atmosphere ??= new Atmosphere();
        // Ambient colour drives the light-catch: motes glow with the sun/moon.
        var ambient = RealtimeLightField.AmbientFor(System.Math.Clamp(RealtimeAmbientLevel(), 0f, 1f));
        // PORT DEVIATION (GUO): budget from the camera's world coverage, not a
        // per-frame tile count. The count changed with every scroll step and
        // made the scaled emission pop on and off (visible fog flicker); the
        // camera estimate only changes on zoom or window resize.
        float zoom = System.Math.Max(0.1f, Camera.Zoom);
        // PORT DEVIATION (GUO): the camera scale is 1/zoom, so the number of
        // tiles across is width * zoom / tileWidth, not width / (tileWidth *
        // zoom). The old estimate was wrong by zoom-squared: at zoom 2.5 it
        // underestimated the visible area by 6.25x and the mote budget was
        // consumed in one corner of the screen instead of spread over the view.
        float tilesAcross = Camera.Bounds.Width * zoom / 44f;
        float tilesDown = Camera.Bounds.Height * zoom / 44f;
        int visibleTiles = System.Math.Max(64, (int)(tilesAcross * tilesDown * 0.55f));
        _atmosphere.Begin(profile, Time.Ticks / 1000.0,
            new Godot.Color(ambient.R, ambient.G, ambient.B), visibleTiles);
        // PORT DEVIATION (GUO): the atmosphere density is derived from the
        // camera zoom through visibleTiles, so a change of zoom can change how
        // much fog is emitted. Log the inputs once per change.
        {
            string key = $"{zoom:0.00}|{visibleTiles}|{profile.AtmoMoteDensity}|{profile.AtmoFogDensity}";
            if (key != _lastAtmosphereKey)
            {
                _lastAtmosphereKey = key;
                GUO.Utility.Logging.Log.Info(
                    $"[atmo] zoom={zoom:0.00} tiles={tilesAcross:0.0}x{tilesDown:0.0} " +
                    $"visible={visibleTiles} mote={profile.AtmoMoteDensity} mist={profile.AtmoGroundMistDensity} " +
                    $"fog={profile.AtmoFogDensity} layers={profile.AtmoFogLayers} cap={profile.AtmoParticleCap}");
            }
        }

        ref var statics = ref Client.Game.UO.FileManager.TileData.StaticData;
        // PORT DEVIATION (GUO): perf. Everything the tile loop below reads that
        // cannot change while it runs is hoisted out of it: the camera
        // transform and viewport, the player tile the distance fades use, the
        // map index, the fog settings and the two depth constants. The loop used
        // to re-read each of them once per tile, ~19 200 times a frame at
        // 2560x1369.
        Godot.Transform2D view = Camera.ViewTransform;
        float viewWidth = Camera.Bounds.Width;
        float viewHeight = Camera.Bounds.Height;
        int playerX = _world.Player.X, playerY = _world.Player.Y;
        int mapIndex = _world.Map.Index;
        bool fogEnabled = profile.AtmoFogLayers > 0;
        // PORT DEVIATION (GUO): fog used the same near-air fade, so a
        // zoomed-out view (more far tiles on screen) thinned out to the
        // 18% floor and read as no fog at all. Fog distance is a user
        // setting now and its floor keeps the density stable at zoom.
        float fogDistance = MathF.Max(1f, 220f * profile.AtmoFogDistance * 0.01f);
        int offX = _offset.X, offY = _offset.Y;
        float depth = MAX_LAYER_DEPTH - 2;
        float fogDepth = MAX_LAYER_DEPTH - 3;

        foreach (Chunk chunk in _visibleChunks)
        {
            if (chunk == null || chunk.IsDestroyed) continue;
            int chunkX = chunk.X * 8, chunkY = chunk.Y * 8;
            for (int y = 0; y < 8; y++)
            for (int x = 0; x < 8; x++)
            {
                if (_atmosphere.Full) return true;
                // PORT DEVIATION (GUO): perf. Screen cull before any per-tile
                // work. The camera transform is an axis-aligned scale plus a
                // translate (Camera.UpdateMatrices), so a tile's screen X
                // depends on sx alone and its screen Y on sy alone; the two
                // expressions below are what Transform2D's operator evaluates,
                // so they agree with the full Vector2 transform bit for bit.
                // X is exact: sx is fixed by the tile.
                int tx = chunkX + x, ty = chunkY + y;
                int sx = (tx - ty) * 22 - offX;
                float screenX = sx * view.X.X + view.Origin.X;
                if (screenX < -160f || screenX > viewWidth + 160f) continue;
                // Y needs the land, and most tiles here have none to fetch yet.
                // Cull it with the whole sbyte Z envelope instead, the same
                // envelope GameScene.ChunkReuse.TileOffScreen uses and wider
                // than any real AverageZ, so this can only reject a tile whose
                // exact test below would reject anyway. The scale is 1/Zoom and
                // Zoom is clamped to [0.5, 2.5] (Scene), so it is positive and
                // screenYMin really is the lower edge.
                int diagonal = (tx + ty) * 22 - offY;
                float screenYMin = (diagonal - (sbyte.MaxValue << 2)) * view.Y.Y + view.Origin.Y;
                float screenYMax = (diagonal - (sbyte.MinValue << 2)) * view.Y.Y + view.Origin.Y;
                if (screenYMax < -160f || screenYMin > viewHeight + 160f) continue;

                // PORT DEVIATION (GUO): the tile's Land comes from the chunk's
                // certified first-Land cache; the old code walked the whole
                // object chain of every tile on screen just to find it.
                Land land = chunk.GetFirstLand(x, y);
                if (land == null) continue;
                int sy = diagonal - (land.AverageZ << 2);
                Godot.Vector2 screen = view * new Godot.Vector2(sx, sy);
                if (screen.X < -160 || screen.Y < -160
                    || screen.X > viewWidth + 160 || screen.Y > viewHeight + 160) continue;
                // PORT DEVIATION (GUO): the old coverage rule, unchanged, now
                // applied only to the tiles that reached the screen, so the
                // common tile never walks a chain.
                if (AtmosphereTileCovered(chunk, x, y)) continue;

                // PORT DEVIATION (GUO): one tile can emit several motes once the
                // density is above 100%; draw every copy with its own scatter.
                if (_atmosphere.TrySample(tx, ty, mapIndex, AtmosphereKind.Mote, out var mote, out int moteCount))
                {
                    float fade = AtmosphereFade(tx, ty, playerX, playerY);
                    long subAt = Atmosphere.SubmitTick(); // PORT DEVIATION (GUO): -profile split
                    for (int i = 0; i < moteCount; i++)
                        _atmosphere.Draw(batcher, mote with { Alpha = mote.Alpha * fade }, sx, sy, depth, i);
                    Atmosphere.AddSubmit(subAt);
                }
                if (land.AverageZ <= 2
                    && _atmosphere.TrySample(tx, ty, mapIndex, AtmosphereKind.Mist, out var mist, out _))
                {
                    float fade = AtmosphereFade(tx, ty, playerX, playerY);
                    long subAt = Atmosphere.SubmitTick(); // PORT DEVIATION (GUO): -profile split
                    _atmosphere.Draw(batcher, mist with { Alpha = mist.Alpha * fade }, sx, sy, depth);
                    Atmosphere.AddSubmit(subAt);
                }
                if (fogEnabled
                    && _atmosphere.TrySample(tx, ty, mapIndex, AtmosphereKind.Fog, out var fog, out _))
                {
                    float fogFade = AtmosphereFogFade(tx, ty, playerX, playerY, fogDistance);
                    long subAt = Atmosphere.SubmitTick(); // PORT DEVIATION (GUO): -profile split
                    _atmosphere.Draw(batcher, fog with { Alpha = fog.Alpha * fogFade }, sx, sy, fogDepth);
                    Atmosphere.AddSubmit(subAt);
                }
            }
        }

        return true;
    }

    /// <summary>
    /// PORT DEVIATION (GUO): perf. The old per-tile rule, kept exact: a tile
    /// holding more than 64 objects emits nothing. Only the tiles that passed
    /// the screen test reach it, so the chain walk is off the common path.
    /// </summary>
    private static bool AtmosphereTileCovered(Chunk chunk, int x, int y)
    {
        int objects = 0;
        for (GameObject obj = chunk.Tiles[x, y]; obj != null; obj = obj.TNext)
            if (++objects > 64)
                return true;

        return false;
    }

    /// <summary>
    /// PORT DEVIATION (GUO): perf. The near-air depth fade, same expression as
    /// before, evaluated only by a family that actually draws with it: it used
    /// to cost every visible tile a sqrt whatever it emitted.
    /// </summary>
    private static float AtmosphereFade(int tx, int ty, int playerX, int playerY)
    {
        // Depth fade: near air is denser, far air thins into haze.
        float dx = tx - playerX, dy = ty - playerY;
        return Math.Clamp(1f - MathF.Sqrt(dx * dx + dy * dy) / 55f, 0.18f, 1f);
    }

    /// <summary>PORT DEVIATION (GUO): perf. The fog-distance fade, same expression, on demand.</summary>
    private static float AtmosphereFogFade(int tx, int ty, int playerX, int playerY, float fogDistance)
    {
        float dx = tx - playerX, dy = ty - playerY;
        return Math.Clamp(1f - MathF.Sqrt(dx * dx + dy * dy) / fogDistance, 0.55f, 1f);
    }
}
