// SPDX-License-Identifier: BSD-2-Clause
// GUO-owned: durable, change-only trace of the light presentation and its
// inputs. Exists so a flicker names itself in the client log instead of
// needing a guess: which texture present the light, whether the source set or
// a source's energy churns, whether the ambient, the reach cache or the GPU
// field flips, and which lamp's shadow mode changed.
using System;
using System.Collections.Generic;
using Godot;
using GUO.Game.GameObjects;
using GUO.Utility.Logging;

namespace GUO.Renderer.Lights;

/// <summary>Who wrote <c>RenderTargets.LightOverride</c> for this frame.</summary>
internal enum LightOwner : byte
{
    None = 0,
    Canvas = 1,
    Speed = 2,
    Other = 3,
}

/// <summary>
/// One line per change, one summary per second, in the client log
/// (<c>%APPDATA%/Godot/app_userdata/GUO/logs/godot.log</c>). Lines start
/// <c>[lighttrace]</c>. On by default on desktop; <c>GUO_LIGHTS_TRACE=0</c>
/// turns it off, <c>=1</c> forces it on. Web/mobile default off.
/// </summary>
internal static class LightFrameTrace
{
    internal const string Key = "GUO_LIGHTS_TRACE";

    // A source's identity: its tile, height and radius. Sub-tile offsets move
    // every frame and are deliberately not part of it.
    private readonly record struct SourceKey(int X, int Y, int Z, int Radius)
    {
        public string Text => $"{X},{Y},{Z},r{Radius}";
        public string TextWithId(uint id) => $"{X},{Y},{Z},r{Radius}#{id:X}";
    }

    private readonly record struct Entry(SourceKey Key, float Energy, uint Id);

    private static bool _read, _on;
    private static long _frame;
    private static long _lastSummaryMs;

    // Owner of the presented light.
    private static LightOwner _owner;
    private static long _ownerToken = long.MinValue;
    private static int _ownerChanges;

    // Source set.
    private static readonly List<Entry> _keys = new(128);
    private static readonly List<Entry> _prevKeys = new(128);
    private static readonly List<string> _scratchAdded = new(4);
    private static readonly List<string> _scratchRemoved = new(4);
    private static int _sourceChanges, _reorders, _energyChanges, _lastCount = -1;
    private static readonly List<string> _energySamples = new(3);

    // Ambient/daylight.
    private static float _level = float.NaN, _daylight = float.NaN;
    private static int _ambientChanges;
    private static long _lastAmbientLogMs;
    private static string _ambientInputs = string.Empty;

    // Camera (the geometry transform the light quad is placed with).
    private static float _zoom = float.NaN, _offsetX = float.NaN, _offsetY = float.NaN;
    private static int _cameraChanges;
    private static long _lastCameraLogMs;

    // Sun/sky terms feeding the ambient and window passes.
    private static float _sunStrength = float.NaN;
    private static int _sunStamps = -1;
    private static bool _sunEnabled;
    private static int _skyChanges;
    private static long _lastSkyLogMs;

    // Reach cache / field.
    private static int _reachComputed, _reachCached = -1, _reachBursts;
    private static bool _gpuBound, _gpuFailed, _gpuKnown;
    private static int _gpuFlips;

    // Lamp shadow assignment.
    private static int _shadowStructural = int.MinValue, _shadowPolarCount = -1;
    private static int _shadowChanges;

    // Pointer pick.
    private static GameObject _lastRaw, _lastAccepted;
    private static int _cursorTurns;

    // RD target lifecycle notes (few keys, change-only).
    private static readonly Dictionary<string, string> _notes = new();

    // Pointer light itself (the cursor source): present/absent and its
    // position, so a blink names itself without guessing from the pick lines.
    private static bool _cursorKnown, _cursorPresent;
    private static float _cursorX, _cursorY, _cursorEnergy;
    private static int _cursorZ, _cursorRadius, _cursorKeyX, _cursorKeyY;
    private static int _cursorSourceChanges, _cursorToggles;

    internal static bool Enabled
    {
        get
        {
            Read();
            return _on;
        }
    }

    private static void Read()
    {
        if (_read) return;
        _read = true;
        string value = System.Environment.GetEnvironmentVariable(Key);
        _on = value is "0" or "off" or "false"
            ? false
            : value is "1" or "on" or "true" || (!OS.HasFeature("web") && !OS.HasFeature("mobile"));
        _lastSummaryMs = NowMs();
    }

    private static long NowMs() => System.Diagnostics.Stopwatch.GetTimestamp() * 1000L
        / System.Diagnostics.Stopwatch.Frequency;

    /// <summary>Start a frame: the notes below belong to it.</summary>
    internal static void BeginFrame()
    {
        if (!Enabled) return;
        _frame++;
        _keys.Clear();
        _reachComputed = 0;
    }

    /// <summary>The texture and blend that present this frame's light.</summary>
    internal static void Owner(LightOwner owner, long token, bool blend, bool lit)
    {
        if (!Enabled) return;
        if (owner == _owner && token == _ownerToken) return;
        // A still frame must keep one owner and one texture id.
        _ownerChanges++;
        string from = _ownerToken == long.MinValue ? "-" : $"0x{_ownerToken:X}";
        Emit($"owner {_owner}({from}) -> {owner}(0x{token:X}) blend={blend} lit={lit}");
        _owner = owner;
        _ownerToken = token;
    }

    /// <summary>This frame's light sources, with their energy.</summary>
    internal static void Sources(ReadOnlySpan<RealtimeLightField.Source> sources)
    {
        if (!Enabled) return;
        for (int i = 0; i < sources.Length; i++)
        {
            ref readonly var s = ref sources[i];
            _keys.Add(new Entry(new SourceKey(s.X, s.Y, s.Z, s.Radius), s.Energy, s.Id));
        }

        var added = _scratchAdded;
        var removed = _scratchRemoved;
        added.Clear();
        removed.Clear();
        for (int i = 0; i < _keys.Count; i++)
            if (!HasKey(_prevKeys, _keys[i].Key)) added.Add(_keys[i].Key.TextWithId(_keys[i].Id));
        for (int i = 0; i < _prevKeys.Count; i++)
            if (!HasKey(_keys, _prevKeys[i].Key)) removed.Add(_prevKeys[i].Key.TextWithId(_prevKeys[i].Id));

        if (added.Count > 0 || removed.Count > 0)
        {
            _sourceChanges++;
            Emit($"sources {_prevKeys.Count} -> {_keys.Count} added=[{string.Join(" ", added)}] " +
                $"removed=[{string.Join(" ", removed)}]");
        }
        else if (!SameOrder())
        {
            // Same set, different order: index-driven shadow rows or the
            // structural lamp choice can then change with it.
            _reorders++;
        }

        // A source that stays but changes brightness is the other on/off
        // signature: a restarted fade, a profile/light-id flip, a spell tail.
        for (int i = 0; i < _keys.Count; i++)
        {
            if (!TryEnergy(_prevKeys, _keys[i].Key, out float before)) continue;
            float after = _keys[i].Energy;
            if (MathF.Abs(after - before) <= MathF.Max(0.0005f, before * 0.005f)) continue;
            _energyChanges++;
            if (_energySamples.Count < 3)
                _energySamples.Add($"{_keys[i].Key.Text}:{before:0.000}->{after:0.000}");
        }

        _lastCount = _keys.Count;
    }

    private static bool HasKey(List<Entry> list, SourceKey key)
    {
        for (int i = 0; i < list.Count; i++) if (list[i].Key.Equals(key)) return true;
        return false;
    }

    private static bool TryEnergy(List<Entry> list, SourceKey key, out float energy)
    {
        for (int i = 0; i < list.Count; i++)
            if (list[i].Key.Equals(key)) { energy = list[i].Energy; return true; }
        energy = 0f;
        return false;
    }

    private static bool SameOrder()
    {
        if (_keys.Count != _prevKeys.Count) return false;
        for (int i = 0; i < _keys.Count; i++)
            if (!_keys[i].Key.Equals(_prevKeys[i].Key)) return false;
        return true;
    }

    private static bool LogNow(ref long lastMs)
    {
        long now = NowMs();
        if (now - lastMs < 1000) return false;
        lastMs = now;
        return true;
    }

    /// <summary>
    /// The ambient chain, once per change: the night floor, the sun/moon slider,
    /// the scale it turns into, the shard level and the ambient the pass
    /// actually receives. Raising Night Floor must raise `final` even when
    /// `slider=0%`.
    /// </summary>
    internal static void AmbientInputs(string path, float nightFloor, float sliderPercent,
        float scale, float shardLevel, Color final)
    {
        if (!Enabled) return;
        string signature = string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"{path}|{nightFloor:0.000}|{sliderPercent:0.0}|{scale:0.000}|{shardLevel:0.0000}|{final.R:0.0000}{final.G:0.0000}{final.B:0.0000}");
        if (signature == _ambientInputs) return;
        _ambientInputs = signature;
        Emit(string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"ambient path={path} nightFloor={nightFloor:0.00} slider={sliderPercent:0}% " +
            $"scale={scale:0.000} shardLevel={shardLevel:0.0000} final={final.R:0.000},{final.G:0.000},{final.B:0.000}"));
    }

    /// <summary>Ambient/daylight inputs; logs when either moves by more than a small epsilon.</summary>
    internal static void Ambient(float level, float daylight)
    {
        if (!Enabled) return;
        bool changed = !float.IsNaN(_level)
            && (MathF.Abs(level - _level) > 0.0005f || MathF.Abs(daylight - _daylight) > 0.0005f);
        if (changed)
        {
            _ambientChanges++;
            if (LogNow(ref _lastAmbientLogMs))
                Emit($"ambient {_level:0.0000}/{_daylight:0.0000} -> {level:0.0000}/{daylight:0.0000} (level/daylight)");
        }

        _level = level;
        _daylight = daylight;
    }

    /// <summary>
    /// The camera the lamp quads are projected with. A still camera keeps them
    /// still; a sub-pixel oscillation here shimmers every light in the scene.
    /// </summary>
    internal static void Camera(float zoom, float offsetX, float offsetY)
    {
        if (!Enabled) return;
        bool known = !float.IsNaN(_zoom);
        bool changed = known && (MathF.Abs(zoom - _zoom) > 0.0005f
            || MathF.Abs(offsetX - _offsetX) > 0.01f || MathF.Abs(offsetY - _offsetY) > 0.01f);
        if (changed)
        {
            _cameraChanges++;
            if (LogNow(ref _lastCameraLogMs))
                Emit($"camera zoom={_zoom:0.00000}->{zoom:0.00000} " +
                    $"offset={_offsetX:0.00},{_offsetY:0.00}->{offsetX:0.00},{offsetY:0.00}");
        }

        _zoom = zoom;
        _offsetX = offsetX;
        _offsetY = offsetY;
    }

    /// <summary>The sun term the ambient pass and the window walk read.</summary>
    internal static void Sky(float strength, bool enabled, int stamps)
    {
        if (!Enabled) return;
        bool changed = !float.IsNaN(_sunStrength)
            && (MathF.Abs(strength - _sunStrength) > 0.0005f || enabled != _sunEnabled || stamps != _sunStamps);
        if (changed)
        {
            _skyChanges++;
            if (LogNow(ref _lastSkyLogMs))
                Emit($"sky strength={_sunStrength:0.000}->{strength:0.000} enabled={_sunEnabled}->{enabled} " +
                    $"stamps={_sunStamps}->{stamps}");
        }

        _sunStrength = strength;
        _sunEnabled = enabled;
        _sunStamps = stamps;
    }

    /// <summary>Reach maps recomputed this frame; a burst recomputes the whole lamp set.</summary>
    internal static void Reach(int computed, int cached)
    {
        if (!Enabled) return;
        _reachComputed = Math.Max(_reachComputed, computed);
        _reachCached = cached;
        // Two per frame is the deliberate stale-blocker budget; more means a
        // cache miss/wipe burst.
        if (computed > 2) _reachBursts++;
    }

    /// <summary>Whether the canvas field sampled a GPU-computed texture, and whether it failed.</summary>
    internal static void FieldGpu(bool bound, bool failed)
    {
        if (!Enabled) return;
        if (_gpuKnown && (bound != _gpuBound || failed != _gpuFailed))
        {
            _gpuFlips++;
            Emit($"field gpu={(_gpuBound ? "bound" : "cpu")} failed={_gpuFailed} -> " +
                $"gpu={(bound ? "bound" : "cpu")} failed={failed}");
        }

        _gpuKnown = true;
        _gpuBound = bound;
        _gpuFailed = failed;
    }

    /// <summary>
    /// Change-only note for the RD target lifecycle: which resource was created
    /// or re-created and why (first use, resize, dispose). A target that is
    /// re-created every frame names itself here instead of only in a RID count.
    /// </summary>
    internal static void Note(string key, string detail)
    {
        if (!Enabled) return;
        if (_notes.TryGetValue(key, out string previous) && previous == detail) return;
        _notes[key] = detail;
        Emit($"{key} {detail}");
    }

    /// <summary>
    /// The pointer-light decision. Logs when the raw hover pick differs from
    /// the last accepted target or the accepted target moves: a raw A/B/A/B
    /// with a still accepted target is the hysteresis working; an accepted
    /// target that moves every frame is the hysteresis being bypassed.
    /// </summary>
    internal static void CursorPick(GameObject raw, GameObject accepted, bool won, ulong frame, GameObject player)
    {
        if (!Enabled) return;
        if (ReferenceEquals(raw, _lastRaw) && ReferenceEquals(accepted, _lastAccepted)) return;
        _lastRaw = raw;
        _lastAccepted = accepted;
        Emit($"cursor pick raw={Describe(raw, player)}({Id(raw)}) accepted={Describe(accepted, player)}({Id(accepted)}) " +
            $"won={won} frame={frame} turns={++_cursorTurns}");
    }

    private static string Id(GameObject obj)
        => obj == null ? "-" : System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj).ToString("X");

    /// <summary>
    /// The pointer light as the field sees it: present or absent, with the
    /// source id, the exact sub-tile position, tile, radius and energy. Logged
    /// on a presence change and when the reach key (the 2-tile block the
    /// pointer source is snapped to, see RealtimeLightEffects.Collect) moves;
    /// a mouse move inside one block only bumps the counter, so the log stays
    /// change-only. <c>cursorSrcChanges</c> in the one-second summary is the
    /// rate: a blink on every mouse move shows up as tens per second.
    /// </summary>
    internal static void CursorSource(bool on, float x, float y, int z, int radius, float energy)
    {
        if (!Enabled) return;
        int keyX = (int)MathF.Floor(x * 0.5f) * 2;
        int keyY = (int)MathF.Floor(y * 0.5f) * 2;
        if (!_cursorKnown && !on)
        {
            // No cursor light yet: the resting state is not a change.
            _cursorKnown = true;
            return;
        }

        bool presenceChanged = !_cursorKnown || on != _cursorPresent;
        bool moved = on && (!presenceChanged
            && (x != _cursorX || y != _cursorY || energy != _cursorEnergy));
        if (moved) _cursorSourceChanges++;
        // The log line only carries the events worth a line: a presence flip or
        // the reach key (the 2-tile block) moving. Every other sub-tile step
        // is counted, not printed, so the file stays change-only.
        bool log = presenceChanged || (on && (keyX != _cursorKeyX || keyY != _cursorKeyY));
        if (!log) return;

        _cursorSourceChanges++;
        if (presenceChanged) _cursorToggles++;
        string was = _cursorKnown
            ? $" (was {(_cursorPresent ? "present" : "absent")} {_cursorX:0.00},{_cursorY:0.00})"
            : string.Empty;
        if (on)
        {
            Emit($"cursor source present id={RealtimeLightEffects.CursorSourceId:X} " +
                $"pos={x:0.00},{y:0.00} z={z} r{radius} energy={energy:0.000} key={keyX},{keyY}{was}");
            _cursorX = x; _cursorY = y; _cursorZ = z;
            _cursorRadius = radius; _cursorEnergy = energy;
            _cursorKeyX = keyX; _cursorKeyY = keyY;
        }
        else
        {
            Emit($"cursor source absent id={RealtimeLightEffects.CursorSourceId:X}{was}");
        }

        _cursorPresent = on;
        _cursorKnown = true;
    }

    private static string Describe(GameObject obj, GameObject player)
    {
        if (obj == null) return "none";
        string kind = ReferenceEquals(obj, player) ? "player" : obj is Entity e ? $"e{e.Serial}" : "obj";
        return $"{kind}@{obj.X},{obj.Y},{obj.Z}";
    }

    /// <summary>Which lamp got the structural lamp pass, and how many got a polar map.</summary>
    internal static void Shadows(int structural, int polarCount)    {
        if (!Enabled) return;
        if (structural == _shadowStructural && polarCount == _shadowPolarCount) return;
        _shadowChanges++;
        Emit($"shadows structural={structural} polar={polarCount} (was {_shadowStructural}/{_shadowPolarCount})");
        _shadowStructural = structural;
        _shadowPolarCount = polarCount;
    }

    /// <summary>End the frame: roll the source set and emit the one-second summary.</summary>
    internal static void EndFrame()
    {
        if (!Enabled) return;
        _prevKeys.Clear();
        _prevKeys.AddRange(_keys);

        long now = NowMs();
        if (now - _lastSummaryMs < 1000) return;
        _lastSummaryMs = now;
        string energy = _energySamples.Count == 0 ? string.Empty : " energy=[" + string.Join(" ", _energySamples) + "]";        // The stable id of every source, once a second: the pointer light has a
        // fixed id, so an id that repeats while the tiles alternate proves the
        // churn comes from the pointer light, not from two lamps.
        var ids = new System.Text.StringBuilder(48 + _keys.Count * 10);
        ids.Append(" ids=[");
        for (int i = 0; i < _keys.Count; i++)
        {
            if (i > 0) ids.Append(' ');
            ids.Append(_keys[i].Id.ToString("X")).Append('@').Append(_keys[i].Key.X)
                .Append(',').Append(_keys[i].Key.Y);
        }

        ids.Append(']');
        string cursor = _cursorPresent
            ? $" cursorSrc=present@{_cursorX:0.00},{_cursorY:0.00},z{_cursorZ},r{_cursorRadius},e{_cursorEnergy:0.000}"
            : " cursorSrc=absent";
        Emit($"1s lights={_lastCount} ownerSwaps={_ownerChanges} sourceChurn={_sourceChanges} " +
            $"cursorSrcChanges={_cursorSourceChanges} cursorToggles={_cursorToggles}{cursor} " +
            $"reorder={_reorders} energyChanges={_energyChanges} ambientChanges={_ambientChanges} " +
            $"cameraChanges={_cameraChanges} skyChanges={_skyChanges} " +
            $"reachBursts={_reachBursts} reachCached={_reachCached} gpuFlips={_gpuFlips} " +
            $"shadowChanges={_shadowChanges} cursorTurns={_cursorTurns}{ids}{energy}");
        _ownerChanges = _sourceChanges = _reorders = _energyChanges = 0;
        _ambientChanges = _cameraChanges = _skyChanges = 0;
        _reachBursts = _gpuFlips = _shadowChanges = _cursorTurns = _cursorSourceChanges = _cursorToggles = 0;
        _energySamples.Clear();
    }

    // GD.Print always reaches godot.log; Log.Info can be filtered by log types.
    private static void Emit(string line) => GD.Print("[lighttrace] " + line);
}
