// SPDX-License-Identifier: BSD-2-Clause
// PORT DEVIATION (GUO): parallel, depth/light-aware Atmosphere layer.
// Does not replace the UO+ AmbientParticles system. Tile-anchored like that
// system, but tinted by the current ambient light and scaled by the light-catch
// setting so motes read as dust in the air and mist pools low. Fully tunable
// from GUO: Lighting and shadows -> Atmosphere.
using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Godot;
using GUO.Configuration;

namespace GUO.Renderer.Atmosphere;

internal enum AtmosphereKind { None, Mote, Mist, Fog }

/// <summary>Stateless, tile-anchored atmosphere. No world entities.</summary>
internal sealed class Atmosphere : IDisposable
{
    internal const int MaximumParticles = 32768;
    // PORT DEVIATION (GUO): motes are quads submitted one by one; at very high
    // density they became the frame's largest CPU stage. Cap the mote family
    // independently of the shared atmosphere budget.
    private const int MaxMoteParticles = 4096;
    internal const int MaximumSamples = 4096;

    private ImageTexture _mote, _mist;
    private int _moteDensity, _mistDensity, _fogDensity, _fogLayers;
    private double _seconds;
    private int _limit, _sampleLimit = MaximumSamples;
    private float _moteScale = 1f, _mistScale = 1f, _fogScale = 1f;
    // Reference view size for the zoom-independent fog/mist density.
    private const float ReferenceTiles = 1000f;
    // PORT DEVIATION (GUO): each family has its own budget and emit scale.
    // A single shared budget meant a dense mote setting starved the mist and
    // fog, so their sliders appeared to fight each other.
    private int _emittedMote, _emittedMist, _emittedFog;
    private float _lightCatch = 1f, _drift = 1f, _size = 1f;
    private float _sizeMin = 0.6f, _sizeMax = 1.4f;
    private float _mistHeight = 0.5f, _wind;
    private Color _ambient = new(1, 1, 1);

    // PORT DEVIATION (GUO): -profile split of the Atmosphere stage, reset each
    // frame by GameScene.DrawAtmosphere. Emit is the per-tile decision (density,
    // budgets, hash, spawn count), update is the particle it builds (drift,
    // alpha, light catch), submit is the quad submission in Draw. A clock read
    // on every TrySample would cost more than the call it measures, so emit and
    // update are timed on one call in TimeEvery and scaled back up; submit is
    // timed per tile that emits.
    private const int TimeEvery = 8;
    private static readonly double ToMs = 1000.0 / Stopwatch.Frequency;
    private static int _timeTick;
    internal static double EmitMs, UpdateMs, SubmitMs;
    // The layer keeps no particle state: every particle is re-derived each
    // frame, so live equals spawned and none can outlive the frame.
    internal static long Live, Spawned, Expired;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long Tick() => PerfStages.Enabled && (++_timeTick & (TimeEvery - 1)) == 0
        ? Stopwatch.GetTimestamp()
        : 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AddEmit(long since)
    {
        if (since != 0) EmitMs += (Stopwatch.GetTimestamp() - since) * ToMs * TimeEvery;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AddUpdate(long since)
    {
        if (since != 0) UpdateMs += (Stopwatch.GetTimestamp() - since) * ToMs * TimeEvery;
    }

    /// <summary>The start of a tile's submission, or 0 when the probe is off.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static long SubmitTick() => PerfStages.Enabled ? Stopwatch.GetTimestamp() : 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void AddSubmit(long since)
    {
        if (since != 0) SubmitMs += (Stopwatch.GetTimestamp() - since) * ToMs;
    }

    internal int Samples { get; private set; }
    internal int Emitted => _emittedMote + _emittedMist + _emittedFog;
    internal bool Full => Samples >= _sampleLimit;

    // PORT DEVIATION (GUO): Seed is the world tile hash, so the per-copy scatter
    // in Draw stays fixed to the tile while the camera scrolls.
    internal readonly record struct Particle(AtmosphereKind Kind, float X, float Y, float Alpha, float Scale, int Seed);

    internal static bool Enabled(Profile p) => p != null && p.AtmosphereEnabled
        && (p.AtmoMoteDensity > 0 || p.AtmoGroundMistDensity > 0 || p.AtmoFogLayers > 0 || p.AtmoShaftsEnabled);

    internal void Begin(Profile profile, double seconds, Color ambient, int visibleTiles)
    {
        _moteDensity = profile.AtmoMoteDensity;
        _mistDensity = profile.AtmoGroundMistDensity;
        _fogLayers = profile.AtmoFogLayers;
        _fogDensity = _fogLayers > 0 ? profile.AtmoFogDensity : 0;
        _lightCatch = profile.AtmoMoteLightCatch * 0.01f;
        _drift = profile.AtmoMoteDrift * 0.01f;
        _mistHeight = Math.Clamp(profile.AtmoGroundMistHeight * 0.01f, 0f, 1f);
        _wind = Math.Clamp(profile.AtmoWind * 0.01f, -1f, 1f);
        _sizeMin = profile.AtmoMoteSizeMin * 0.01f;
        _sizeMax = MathF.Max(_sizeMin, profile.AtmoMoteSizeMax * 0.01f);
        _size = (_sizeMin + _sizeMax) * 0.5f;
        _ambient = ambient;
        _seconds = double.IsFinite(seconds) ? Math.Max(0, seconds) : 0;
        // PORT DEVIATION (GUO): the atmosphere has its own budget. The shared
        // AmbientParticleCap is still used by the UO+ ambient particles, and
        // reusing it here capped the mote layer at 512 no matter the density.
        _limit = Math.Clamp(profile.AtmoParticleCap, 0, MaximumParticles);
        // PORT DEVIATION (GUO): a fixed particle budget used to run out on the
        // near tiles, so zooming out spread the same handful of quads over a
        // much larger view and the fog vanished. Scale the emit chance to the
        // visible tile count instead, so the budget covers the whole screen at
        // any zoom while the per-screen density stays the same.
        //
        // PORT DEVIATION (GUO): motes scale separately from fog/mist. The mote
        // slider now reaches 100x its old maximum, and a combined chance would
        // have driven the fog scale to zero as soon as motes were dense. Each
        // family spreads the same budget over the screen on its own.
        _moteScale = Quantise(_limit, visibleTiles * (_moteDensity / 800f));
        // PORT DEVIATION (GUO): fog and mist are a screen effect, not a world
        // one. Quantising against visibleTiles made the total particle count
        // proportional to the tile count, so the same settings produced a thick
        // blanket zoomed out and almost nothing zoomed in. Scale against a
        // reference view instead: fewer visible tiles means more per tile, so
        // the count on screen stays the same at any zoom.
        _mistScale = MistScale(visibleTiles);
        _fogScale = MistScale(visibleTiles);
        _sampleLimit = Math.Max(MaximumSamples, visibleTiles * 3);
        Samples = 0;
        _emittedMote = _emittedMist = _emittedFog = 0;
    }

    // PORT DEVIATION (GUO): 1/256 steps instead of 1/32. At 100x density the
    // budget scale is small, and the old floor(scale*32)/32 rounded it to zero,
    // which made the densest setting emit nothing at all.
    /// <summary>Per-tile chance that keeps the on-screen fog/mist count steady as the view zooms.</summary>
    private float MistScale(int visibleTiles)
        => Math.Clamp(ReferenceTiles / Math.Max(1f, visibleTiles), 0.25f, 8f);

    private static float Quantise(int limit, float expected)
    {
        if (limit <= 0) return 0f;
        float scale = MathF.Min(1f, limit * 0.9f / MathF.Max(1f, expected));
        return MathF.Max(1f / 256f, MathF.Floor(scale * 256f) / 256f);
    }

    internal bool TrySample(int x, int y, int map, AtmosphereKind kind, out Particle particle, out int count)
    {
        long t0 = Tick(); // PORT DEVIATION (GUO): -profile split, the decision
        particle = default;
        count = 0;
        if (Full)
        {
            AddEmit(t0);
            return false;
        }
        Samples++;
        int density = kind switch
        {
            AtmosphereKind.Mote => _moteDensity,
            AtmosphereKind.Mist => _mistDensity,
            AtmosphereKind.Fog => _fogDensity,
            _ => 0
        };
        float densityScale = kind switch
        {
            AtmosphereKind.Mote => _moteScale,
            AtmosphereKind.Mist => _mistScale,
            _ => _fogScale
        };
        int used = kind switch
        {
            AtmosphereKind.Mote => _emittedMote,
            AtmosphereKind.Mist => _emittedMist,
            _ => _emittedFog
        };
        if (density == 0 || densityScale <= 0f || used >= _limit)
        {
            AddEmit(t0);
            return false;
        }
        if (kind == AtmosphereKind.Mote && used >= MaxMoteParticles)
        {
            AddEmit(t0);
            return false;
        }
        uint hash = Hash(x, y, map);
        // PORT DEVIATION (GUO): the per-tile expected count is density/800.
        // Above 100% that is more than one, so the whole part is emitted for
        // every tile and the remainder is a per-tile hash decision. The old
        // single hash test capped the layer at one mote per tile no matter how
        // high the slider went.
        float expected = density * densityScale / 800f;
        int n = (int)expected;
        if (expected - n > 0f && (hash & 0xFFFFu) / 65536f < expected - n) n++;
        if (n <= 0)
        {
            AddEmit(t0);
            return false;
        }
        n = Math.Min(n, _limit - used);
        if (n <= 0)
        {
            AddEmit(t0);
            return false;
        }

        long t1 = t0 != 0 ? Stopwatch.GetTimestamp() : 0; // PORT DEVIATION (GUO): -profile split

        double period = kind switch
        {
            AtmosphereKind.Mote => 11,
            AtmosphereKind.Mist => 26,
            _ => 40
        };
        float phase = (float)((_seconds / period + ((hash >> 10) & 1023) / 1024.0) % 1);
        // Motes wander in a random direction of their own; mist barely moves
        // and pools; fog drifts slowly. A hash-chosen angle gives every speck
        // its own heading instead of the old shared left-right sway.
        float angle = ((hash >> 20) & 1023u) / 1024f * MathF.Tau;
        float swing = MathF.Sin(phase * MathF.Tau);
        float driftX = kind switch
        {
            AtmosphereKind.Mote => MathF.Cos(angle) * 7f * swing,
            AtmosphereKind.Mist => MathF.Sin(phase * MathF.Tau) * 1.5f + _wind * (phase - 0.5f) * 40f,
            _ => MathF.Sin(phase * MathF.Tau) * 9f + _wind * (phase - 0.5f) * 60f
        };
        float driftY = kind == AtmosphereKind.Mote ? MathF.Sin(angle) * 7f * swing : 0f;
        float alpha = MathF.Sin(phase * MathF.PI);
        alpha *= kind switch
        {
            AtmosphereKind.Mote => 0.55f,
            AtmosphereKind.Mist => 0.30f,
            _ => 0.10f * (1f + 0.35f * _fogLayers)
        };
        // Light catch: brighter near light, invisible in deep dark.
        float lum = _ambient.R * 0.2126f + _ambient.G * 0.7152f + _ambient.B * 0.0722f;
        alpha *= Math.Clamp(0.35f + _lightCatch * lum, 0f, 1.5f);
        float scale = kind switch
        {
            // Each mote picks its own size inside the configured range.
            AtmosphereKind.Mote => _sizeMin + (_sizeMax - _sizeMin) * (((hash >> 6) & 255u) / 255f),
            AtmosphereKind.Mist => _size * 2.4f,
            _ => _size * (4f + 2f * _fogLayers)
        };
        particle = new Particle(kind, driftX * _drift, (phase - 0.5f) * (kind == AtmosphereKind.Mote ? 20 : 6) + driftY * _drift, alpha, scale, unchecked((int)hash));
        count = n;
        switch (kind)
        {
            case AtmosphereKind.Mote: _emittedMote += n; break;
            case AtmosphereKind.Mist: _emittedMist += n; break;
            default: _emittedFog += n; break;
        }

        AddUpdate(t1); // PORT DEVIATION (GUO): -profile split, the particle build
        return true;
    }

    private static uint Hash(int x, int y, int map)
    {
        uint h = unchecked((uint)x * 374761393u + (uint)y * 668265263u + (uint)map * 2246822519u);
        h = (h ^ (h >> 13)) * 1274126177u;
        return h ^ (h >> 16);
    }

    internal void Draw(UltimaBatcher2D batcher, in Particle p, int tileX, int tileY, float depth, int index = 0)
    {
        int x = tileX + (int)p.X, y = tileY + (int)p.Y;
        float alpha = p.Alpha;
        float scale = p.Scale;
        if (index > 0)
        {
            // PORT DEVIATION (GUO): copies emitted from one tile are spread in a
            // small deterministic cloud, with a slightly varied alpha, so a dense
            // setting reads as dust instead of one stack of identical specks.
            // Seeded by the world tile hash, not the screen position, so the
            // cloud does not move when the camera scrolls.
            uint h = Hash(p.Seed, index * 7919, index * 31 + 17);
            x += (int)(h & 31u) - 16;
            y += (int)((h >> 8) & 31u) - 16;
            alpha *= 0.55f + ((h >> 16) & 255u) / 255f * 0.45f;
            scale *= 0.7f + ((h >> 24) & 255u) / 255f * 0.6f;
        }
        if (p.Kind == AtmosphereKind.Mist || p.Kind == AtmosphereKind.Fog)
        {
            _mist ??= CreateMist();
            // Ground mist height controls the band's vertical size and how high
            // it sits above the ground; wind drifts it sideways.
            int w = (int)(120 * scale), h = (int)(30 * scale * (0.4f + 1.2f * _mistHeight));
            var rect = new GUO.Compat.Rectangle(x - w / 2, y - (int)(h * (0.25f + 0.5f * _mistHeight)), w, h);
            // Tint by ambient so mist takes the time-of-day colour.
            batcher.Draw(_mist, rect, new Vector3(0, 0, alpha), depth);
        }
        else
        {
            _mote ??= CreateMote();
            int s = Math.Max(1, (int)scale);
            var rect = new GUO.Compat.Rectangle(x, y, s, s);
            batcher.Draw(_mote, rect, new Vector3(0, 0, alpha), depth);
        }
    }

    private static ImageTexture CreateMote()
    {
        // Small warm dust speck, premultiplied (ADR-0003).
        byte[] rgba = new byte[8 * 8 * 4];
        for (int y = 0; y < 8; y++)
        for (int x = 0; x < 8; x++)
        {
            float dx = (x - 3.5f) / 4f, dy = (y - 3.5f) / 4f;
            float a = Math.Max(0, 1 - dx * dx - dy * dy);
            int i = (y * 8 + x) * 4;
            rgba[i] = (byte)(235 * a);
            rgba[i + 1] = (byte)(215 * a);
            rgba[i + 2] = (byte)(170 * a);
            rgba[i + 3] = (byte)(255 * a);
        }
        using Image image = Image.CreateFromData(8, 8, false, Image.Format.Rgba8, rgba);
        return ImageTexture.CreateFromImage(image);
    }

    private static ImageTexture CreateMist()
    {
        // 256x64 linear ramp with an ordered alpha dither: the fog quads are
        // scaled up to a few thousand pixels, and the old 96x24 texture showed
        // its 8-bit steps as hard banding lines.
        const int w = 256, h = 64;
        byte[] rgba = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            float dx = (x - (w - 1) * 0.5f) / (w * 0.5f), dy = (y - (h - 1) * 0.5f) / (h * 0.5f);
            float a = Math.Max(0, 1 - dx * dx - dy * dy);
            a *= a;
            // Ordered dither so the 8-bit alpha does not contour when scaled.
            float dither = (((x * 7 + y * 13) & 7) / 8f - 0.5f) * (6f / 255f);
            a = Math.Clamp(a + dither, 0f, 1f);
            int i = (y * w + x) * 4;
            // Warm off-white so lit mist reads as glowing air, not cold grey.
            rgba[i] = (byte)(215 * a);
            rgba[i + 1] = (byte)(198 * a);
            rgba[i + 2] = (byte)(170 * a);
            rgba[i + 3] = (byte)(255 * a);
        }
        using Image image = Image.CreateFromData(w, h, false, Image.Format.Rgba8, rgba);
        return ImageTexture.CreateFromImage(image);
    }

    public void Dispose() { _mote?.Dispose(); _mist?.Dispose(); _mote = _mist = null; }
}
