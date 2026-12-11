// SPDX-License-Identifier: BSD-2-Clause
// GUO-owned (ADR-0039): the Realtime lights option, kept out of the ported GameScene.cs.

using System;
using System.Collections.Generic;
using Godot;
using GUO.Assets;
using GUO.Configuration;
using GUO.Game.GameObjects;
using GUO.Game.Map;
using GUO.Renderer;
using GUO.Renderer.Lights;
using GUO.Utility;
using GUO.Utility.Logging;

namespace GUO.Game.Scenes
{
    internal partial class GameScene
    {
        // PORT DEVIATION (GUO): Realtime lights (ADR-0039). The classic loop
        // collects light offers as screen positions; this path records the
        // same offers with their tile, lights a field on the tile grid and
        // draws it into a target of its own, which RenderTargets.Draw blends
        // where the classic light target goes. Off: none of this is built.
        private RealtimeLightField _rtField;
        private RealtimeLightTarget _rtTarget;

        /// <summary>Per frame, before the world draw: the spell-burst table follows the Spell lighting option.</summary>
        private static void PrepareSpellLights()
        {
            if (!SpellLighting.Enabled(ProfileManager.CurrentProfile)) RealtimeLightEffects.ClearSpells();
            else RealtimeLightEffects.LimitSpells(SpellLighting.Budget(ProfileManager.CurrentProfile));
        }
        // ADR-0039 GPU field: desktop Forward+/Mobile computes the fine sum and
        // encode on the render thread. Null means the exact CPU path is in use
        // (web/mobile, Compatibility, an unsupported device, or a GPU failure).
        private RealtimeLightFieldGpu _rtGpuField;
        private bool _rtGpuTried;
        private RealtimeLightField.Source[] _rtSources;
        private int _rtSourceCount;
        private readonly Dictionary<uint, float> _lightFade = new();
        private readonly Dictionary<uint, int> _lightFadeMissing = new();
        private readonly HashSet<uint> _lightFadeSeen = new();
        private readonly HashSet<uint> _lightFadeSeenLast = new();
        private readonly List<(float key, GameObject obj)> _rtSprites = new();
        private long _rtLogAt;
        private int _rtRoofs, _rtAbove, _rtDarkQuads, _rtWallFaces;
        private byte[] _rtFieldBytes;
        private bool _rtGpuBoundLast;
        // Port-deviation: the pointer light's held hover target and the
        // gather-gated stability filter for the per-frame hover pick (see
        // TryRealtimeCursorPoint).
        private RealtimeLightEffects.CursorPickHold _rtCursorHold;
        private readonly RadiusHold _rtRadius = new();

        // PORT DEVIATION (GUO): the target's geometry is retained in
        // world-anchored pixels; these say what it was built for. A camera move
        // is not among them: it only updates the item transform. The field
        // uploads when its inputs change (desktop; a web/mobile build may
        // throttle the field only).
        private bool _rtDrawn;
        private float _rtLastZoom = 1f;
        private int _rtLastGridW, _rtLastGridH, _rtLastOriginX, _rtLastOriginY;
        private int _rtGeometryBuilds;

        // The field texture is recomputed when its inputs change: the sources,
        // ambient/daylight/soften or the blocker grid. An unchanged field is
        // reused exactly (the target keeps its texture and roof ambient).
        private bool _rtFieldValid;
        private float _rtLastLevel, _rtLastDaylight;
        private int _rtLastSoften;
        private RealtimeLightField.Source[] _rtLastSources = Array.Empty<RealtimeLightField.Source>();
        private int _rtLastSourceCount;

        // The blocker grid is rebuilt only when its chunks or bounds change
        // (its walk is a full chunk pass; it used to run every frame).
        private ulong _rtGridVersion = ulong.MaxValue;
        private int _rtGridOriginX, _rtGridOriginY, _rtGridW, _rtGridH;

        // The grid depends on land/static content, not on every walking
        // mobile (ObjectsVersion bumped for those). Content stamps catch a
        // real change; a slow force covers dynamic statics (doors, dropped
        // items), as the speed-mode grid does.
        private long _rtNextGridForce;
        private static readonly long RtGridForceTicks = 750 * System.Diagnostics.Stopwatch.Frequency / 1000;

        // A changed field was throttled at ~10 Hz on the web to keep its cost
        // out; desktop uploads it the same frame. A geometry rebuild is never
        // throttled.
        private long _rtLastFieldTicks;
        private static readonly long RtFieldIntervalTicks = 100 * System.Diagnostics.Stopwatch.Frequency / 1000;
        private static readonly bool RtThrottleField = OS.HasFeature("web") || OS.HasFeature("mobile");

        /// <summary>Margin of tiles around the visible chunks, so a light just off screen still reaches in.</summary>
        private const int RtMargin = 8;

        /// <summary>
        /// Extra screen pixels of geometry kept around the target: the retained
        /// quads must still cover the view after the camera moves within the
        /// same visible chunk set (one chunk is 8 tiles, 352 px across).
        /// </summary>
        private const int RtRetainMargin = 512;

        /// <summary>Effective screen diameter per tile after corner averaging and falloff.</summary>
        private const float RadiusDiameter = 44f;

        /// <summary>Grid side cap, cells (a zoomed-out 4K view fits well inside).</summary>
        private const int RtMaxSide = 192;

        /// <summary>Existing world offers take priority; bursts use remaining budget.</summary>
        private const int RtSourceCapacity = RealtimeLightEffects.FrameLightCap;

        /// <summary>On, in game, and not during the black-and-white death frame (the classic path runs then).</summary>
        public bool UseRealtimeLights =>
            ProfileManager.CurrentProfile != null
            && ProfileManager.CurrentProfile.RealtimeLights
            && !Renderer.SpeedMode.SpeedModeDebug.Active // PORT DEVIATION (GUO): ADR-0048 replaces the CPU field.
            && _world.InGame
            && !(_world.Player.IsDead && ProfileManager.CurrentProfile.EnableBlackWhiteEffect);

        /// <summary>The mode's light texture for this frame, or null for the classic target.</summary>
        internal Texture2D RealtimeLightTexture { get; private set; }

        /// <summary>
        /// Called from AddLight once a light offer is accepted: keep its tile.
        /// <paramref name="graphic"/> is the lit item's graphic (the light
        /// profile file's key, with the light id).
        /// </summary>
        private void RecordRealtimeLight(GameObject obj, ushort graphic, ref LightData light)
        {
#if DEBUG
            ObserveAttributionLight(obj,"record-source-entry");
#endif
            if ((!UseRealtimeLights && !UseSpeedLights) || obj == null) {
#if DEBUG
                ObserveAttributionLight(obj,"record-source-mode-null-reject");
#endif
                return;
            } // PORT DEVIATION (GUO): ADR-0048 same offers.
            // Dedupe: the chunk scan and a drawn object can offer the same light.
            long sourceKey = obj is Entity keyed
                ? keyed.Serial
                : ((long)obj.X << 40) ^ ((long)obj.Y << 24) ^ ((long)(obj.Z + 128) << 8) ^ obj.Graphic;
            if (!_rtKeys.Add(sourceKey))
            {
                return;
            }

            _rtSources ??= new RealtimeLightField.Source[RtSourceCapacity];
            if (_rtSourceCount >= LightsLoader.MAX_LIGHTS_DATA_INDEX_COUNT) {
#if DEBUG
                ObserveAttributionLight(obj,"record-source-capacity-reject");
#endif
                return;
            }

            // PORT DEVIATION (GUO): one light id per object, whichever offer
            // path saw it. AddLight used tiledata Layer for a static/multi while
            // the chunk scan used LightIndex; Layer is 0 for a lamp, so GetLight
            // returned no texture and the fallback radius (3) replaced the real
            // one (5). When the two paths alternate (drawn sprite vs scan-only)
            // the radius - and with it the reach and the field - toggled every
            // frame. Carried items keep the offer's id as before.
            byte lightId = obj is Static st && graphic == st.Graphic ? (byte)st.ItemData.LightIndex
                : obj is Multi mu && graphic == mu.Graphic ? (byte)mu.ItemData.LightIndex
                : light.ID;

            ref readonly var info = ref Client.Game.UO.Lights.GetLight(lightId);
            // Width is a diameter, not a radius. Widening it washed together
            // nearby carriers and lamps into one nearly saturated plaza.
            int baseRadius = info.Texture == null ? 3 : Math.Max(2, (int)MathF.Round(info.UV.Width / RadiusDiameter));
            int radius = baseRadius;

            // The light profile file (section 45): unset fields keep the offer's.
            var profiles = RealtimeLightProfiles.Current;
            LightProfile p = profiles.Resolve(graphic, lightId);
            if (p.Radius > 0) radius = p.Radius;
            if (p.RadiusScale > 0f) radius = Math.Max(1, (int)MathF.Round(radius * p.RadiusScale));
            Godot.Color color = p.Color ?? RealtimeLightColor(light.Color, light.IsHue);
            LightCurve curve = p.Curve ?? LightCurve.B;
            float energy = p.Energy > 0f ? p.Energy : RealtimeLightField.Energy;

            // PORT DEVIATION (GUO): the GUO lighting panel's range, brightness
            // and energy drive this path too. They were speed-mode only, which
            // left a browser (no RenderingDevice) with no controls for the
            // lighting it actually draws. 100% each is the neutral default.
            Profile profile = ProfileManager.CurrentProfile;
            float rangeMul = 1f;
            if (profile != null)
            {
                rangeMul = Math.Clamp(profile.SpeedModeLightRange, 25, 2000) * 0.01f;
                float energyMul = Math.Clamp(profile.SpeedModeLightBrightness, 25, 200) * 0.01f
                    * Math.Clamp(profile.SpeedModeLightEnergy, 25, 1000) * 0.01f;
                radius = Math.Max(1, (int)MathF.Round(radius * rangeMul));
                energy *= energyMul;
            }
            // PORT DEVIATION (GUO): fade in over ~1s when a light first comes
            // into view, so it does not flash on at full brightness.
            uint fadeKey = obj is Entity ent ? ent.Serial : 0u;
            if (fadeKey == 0u) fadeKey = (uint)(obj.X * 100000 + obj.Y * 100 + obj.Z + 1000000);
            // PORT DEVIATION (GUO): a stationary lamp keeps one radius. Even with
            // the id above stable, a term that flips (a profile row, a light
            // texture load) must not toggle 3<->5 every frame; a new value has to
            // hold for three frames before it replaces the shown one.
            int computedRadius = radius;
            radius = _rtRadius.Resolve(fadeKey, computedRadius, Engine.GetProcessFrames());
            _lightFadeSeen.Add(fadeKey);
            float fade = _lightFade.TryGetValue(fadeKey, out var f) ? f : 0f;
            fade = MathF.Min(1f, fade + (float)Time.Delta);
            _lightFade[fadeKey] = fade;
            _lightFadeMissing.Remove(fadeKey);
            energy *= fade;
            float[] custom = curve == LightCurve.Custom ? profiles.CustomCurve(p.CustomCurve) : null;
            // Invert the world's isometric projection of the walking offset.
            // The visibility grid stays tile based; radial falloff follows the
            // same continuous position as the mobile or moving effect sprite.
            float ox = (obj.Offset.X + obj.Offset.Y) / 44f;
            float oy = (obj.Offset.Y - obj.Offset.X) / 44f;
            // PORT DEVIATION (GUO): a carried item keeps Z=0 (classic UO leaves the
            // equipped item's Z untouched); using it put the light's source under
            // the floor, so one step from a wall its rays were blocked by the
            // ground/wall base and the whole pool switched off. A held light is at
            // its carrier's Z.
            int sourceZ = obj.Z;
            if (obj is Item carried && carried.Container != 0
                && _world.Mobiles.TryGetValue(carried.Container, out Mobile holder) && holder != null
                && !holder.IsDestroyed)
                sourceZ = holder.Z + (int)carried.Offset.Z;
            _rtSources[_rtSourceCount++] = new RealtimeLightField.Source(
                obj.X, obj.Y, sourceZ, radius, color, ox, oy, curve, energy, custom, fadeKey);
#if DEBUG
            ObserveAttributionLight(obj,"record-source-added",lightId:light.ID);
#endif
        }

        /// <summary>
        /// The geometry decision: the retained land and static quads are
        /// rebuilt only when something structural changed (or the target is
        /// new/missing). A camera move only updates their transform.
        /// </summary>
        internal static bool RealtimeGeometryNeedsBuild(
            bool drawn, bool worldChanged, bool gridChanged, bool zoomChanged, bool targetMissing)
            => !drawn || worldChanged || gridChanged || zoomChanged || targetMissing;

        /// <summary>
        /// The field decision: update when this frame's inputs differ from the
        /// uploaded field (sources, ambient, soften, grid) or the geometry was
        /// rebuilt. An unchanged field is reused exactly, so an idle frame
        /// costs nothing and a camera move never recomputes it. A throttled
        /// platform (web/mobile) may defer a changed field, but never one
        /// behind a geometry rebuild.
        /// </summary>
        internal static bool RealtimeFieldNeedsUpdate(bool fieldChanged, bool geometryBuilt, bool throttled)
            => geometryBuilt || (fieldChanged && !throttled);

        /// <summary>Classic clears its target; the mode's texture is the override.</summary>
        private bool PrepareRealtimeLightTarget(UltimaBatcher2D batcher, RenderTargets renderTargets)
        {
            // PORT DEVIATION (GUO): age out fade entries for lights that left view.
            var toRemove = new List<uint>();
            foreach (var key in _lightFade.Keys)
            {
                if (_lightFadeSeenLast.Contains(key)) continue;
                int miss = _lightFadeMissing.TryGetValue(key, out var m) ? m + 1 : 1;
                if (miss > 30) toRemove.Add(key);
                else _lightFadeMissing[key] = miss;
            }
            foreach (var k in toRemove) { _lightFade.Remove(k); _lightFadeMissing.Remove(k); }
            _lightFadeSeenLast.Clear();
            foreach (var k in _lightFadeSeen) _lightFadeSeenLast.Add(k);
            _lightFadeSeen.Clear();

            if (!SpellLighting.Enabled(ProfileManager.CurrentProfile)) RealtimeLightEffects.ClearSpells();
            else RealtimeLightEffects.LimitSpells(SpellLighting.Budget(ProfileManager.CurrentProfile));
            if (!UseRealtimeLights)
            {
                if (_rtTarget != null) ResetRealtimeLights(renderTargets);
                return false;
            }

            batcher.SetRenderTarget(renderTargets.LightRenderTarget);
            batcher.Clear(new Godot.Color(0, 0, 0, 0));
            batcher.SetRenderTarget(null);
            return true;
        }

        private void ResetRealtimeLights(RenderTargets renderTargets)
        {
            _rtTarget?.Dispose();
            _rtTarget = null;
            _rtGpuField?.Dispose();
            _rtGpuField = null;
            _rtGpuTried = false;
            _rtField = null;
            _rtSourceCount = 0;
            _rtKeys.Clear();
            _rtDrawn = false;
            _rtFieldValid = false;
            _rtLastSourceCount = 0;
            // The next field instance must build its own grid, even in the
            // same chunk bounds.
            _rtGridVersion = ulong.MaxValue;
            _rtNextGridForce = 0;
            _rtLastGridW = _rtLastGridH = _rtLastOriginX = _rtLastOriginY = 0;
            RealtimeLightTexture = null;
            if (renderTargets != null) renderTargets.LightOverride = null;
        }

        /// <summary>After the world draw: consume this frame's offers and draw the field.</summary>
        private void DrawRealtimeLights(RenderTargets renderTargets, ref Transform2D matrix)
        {
            if (!UseRealtimeLights)
            {
                return;
            }

            var lightTarget = renderTargets.LightRenderTarget;
            if (lightTarget == null || _visibleChunks.Count == 0)
            {
                renderTargets.LightOverride = null;
                RealtimeLightTexture = null;
                _rtSourceCount = 0;
            _rtKeys.Clear();
                _lightCount = 0;
                return;
            }

            long t0 = RealtimeLightsDebug.Stamp();
            try
            {
                _rtField ??= new RealtimeLightField();
                _rtTarget ??= new RealtimeLightTarget();
                if (_rtTarget.Width != lightTarget.Width || _rtTarget.Height != lightTarget.Height)
                {
                    _rtDrawn = false;
                }
                _rtTarget.EnsureSize(lightTarget.Parent, lightTarget.Width, lightTarget.Height);
                if (!_rtTarget.IsBuilt)
                {
                    renderTargets.LightOverride = null;
                    return;
                }

                bool gridRebuilt = BuildRealtimeGrid();
                long t1 = RealtimeLightsDebug.Stamp();

                // PORT DEVIATION (GUO): the cursor light is set once per frame in
                // UpdateRealtimeCursorLight (GameScene.Draw), before both paths.
                Profile profile = ProfileManager.CurrentProfile;

                // Spell-effect lights (RealtimeLightEffects) after the offers.
                _rtSources ??= new RealtimeLightField.Source[RtSourceCapacity];
                int temporary = RealtimeLightEffects.Collect(Time.Ticks, _rtSources, _rtSourceCount,
                    SpellLighting.Enabled(ProfileManager.CurrentProfile));
                _rtSourceCount += temporary;
                // PORT DEVIATION (GUO): the same stable source order as the
                // speed path, so index-keyed inputs cannot change on their own.
                new Span<RealtimeLightField.Source>(_rtSources, 0, _rtSourceCount).Sort(RtSourceOrder);
                var sources = new ReadOnlySpan<RealtimeLightField.Source>(_rtSources, 0, _rtSourceCount);
                LightFrameTrace.Sources(sources);

                // PORT DEVIATION (GUO): the canvas realtime target's ambient is
                // the world/classic light level (plus the panel's night floor),
                // then scaled by the UO+ Sun/moon daylight factor below. That
                // slider no longer zeroes the target through a raw 0..1 ambient
                // multiplier; 0% is handled by ClassicDaylightMultiplier.
                float level = RealtimeAmbientLevel();
                float nightFloor = profile == null
                    ? 0f
                    : Math.Clamp(profile.SpeedModeNightFloor, 0, 100) * 0.01f;
                int soften = profile == null
                    ? 1
                    : 1 + Math.Clamp(profile.SpeedModeSoften, 0, 10) / 4;
                // The floor is passed separately: it is applied after the daylight
                // scale, so 0% sun/moon brightness cannot zero it (see Prepare).
                float ambientLevel = level;
                // The same UO+ Sun/moon slider that drives classic canvas
                // daylight also scales this target's ambient. 0% is true 0,
                // 100% is unity, 200% is 2; additive lamp sprites are
                // untouched. The procedural land shader also receives the
                // slider, so 0% is black away from lamps; 200% can clip.
                // PORT DEVIATION (GUO): the browser now follows the simulated
                // day too, so the canvas path's ambient matches the Depth
                // World's. (It used to keep the stored Sun / moon slider,
                // which left web out of parity.)
                int ambientPercent = GUO.Renderer.SpeedMode.Shadows.SunCycle.AmbientPercent(profile);
                float daylight = ClassicDaylightMultiplier(ambientPercent);
                Vector3 ambientTint = GUO.Renderer.SpeedMode.Shadows.SunCycle.AmbientTint(profile);
                // PORT DEVIATION (GUO): the target's geometry is retained in
                // world-anchored pixels. Only a structural change rebuilds it:
                // a new/missing target, a world-grid rebuild (content stamps or
                // the slow force) or a zoom change. A camera move is just the
                // item transform; light sources are the field texture, never
                // the geometry.
                float zoom = matrix.X.X > 0.01f ? matrix.X.X : 1f;
                bool gridMoved = gridRebuilt
                    || _rtLastGridW != _rtField.Width || _rtLastGridH != _rtField.Height
                    || _rtLastOriginX != _rtField.OriginX || _rtLastOriginY != _rtField.OriginY;
                bool geometryChanged = RealtimeGeometryNeedsBuild(
                    _rtDrawn,
                    gridRebuilt,
                    gridMoved,
                    Math.Abs(zoom - _rtLastZoom) > 0.0001f,
                    _rtTarget.Texture == null);

                // Field inputs: this frame's sources (sub-tile offsets and fade
                // energies included), the ambient/daylight/soften values and
                // the blocker grid. A changed field uploads this frame; an
                // unchanged one is reused exactly, so an idle frame costs
                // nothing. Web/mobile may defer a change, never a rebuild.
                if (_rtLastSources.Length < _rtSources.Length)
                {
                    _rtLastSources = new RealtimeLightField.Source[_rtSources.Length];
                }
                // A render-thread GPU failure (no device, unsupported format,
                // shader/buffer failure) must rebind the CPU field even when no
                // input changed, so the target never keeps a stale GPU texture.
                if (_rtGpuField != null && _rtGpuField.Failed && _rtFieldValid)
                {
                    _rtFieldValid = false;
                }

                bool fieldChanged = gridMoved || !_rtFieldValid
                    || ambientLevel != _rtLastLevel
                    || daylight != _rtLastDaylight
                    || soften != _rtLastSoften
                    || !SameRealtimeSources(sources,
                        new ReadOnlySpan<RealtimeLightField.Source>(_rtLastSources, 0, _rtLastSourceCount));

                // Desktop updates a changed field every frame. Only a
                // throttled platform (web/mobile) may reuse it; a geometry
                // rebuild never waits for the throttle.
                long fieldNow = System.Diagnostics.Stopwatch.GetTimestamp();
                bool throttled = RtThrottleField && _rtDrawn
                    && fieldNow - _rtLastFieldTicks < RtFieldIntervalTicks;
                bool updateField = RealtimeFieldNeedsUpdate(fieldChanged, geometryChanged, throttled);

                // World-anchored geometry composes exactly like the world draw:
                // screen = view * (world - offset).
                Transform2D view = RealtimeLightTarget.AnchoredView(
                    matrix, new Vector2(_offset.X, _offset.Y));

                double fieldMs = 0, geometryMs = 0, viewMs = 0, uploadMs = 0, gpuMs = 0;
                if (updateField)
                {
                    _rtLastFieldTicks = fieldNow;
                    long f0 = RealtimeLightsDebug.Stamp();
                    bool gpuActive = EnsureRealtimeGpuField();
                    bool gpuBound = false;
                    if (gpuActive)
                    {
                        // CPU prep only: reach maps (cache hits while walking),
                        // ambient and source metadata. The fine sum/encode is
                        // this frame's compute dispatch, run at FramePreDraw.
                        _rtField.Prepare(ambientLevel, sources, daylight, soften, nightFloor, ambientTint);
                        long u0 = RealtimeLightsDebug.Stamp();
                        bool submitted = _rtGpuField.Submit(_rtField);
                        uploadMs = RealtimeLightsDebug.Ms(u0, RealtimeLightsDebug.Stamp());
                        gpuMs = _rtGpuField.LastDispatchMs;
                        // A rejected submission must use the exact CPU field
                        // this frame, never last frame's GPU texture.
                        gpuBound = submitted && _rtGpuField.HasField(_rtField.FineWidth, _rtField.FineHeight);
                        _rtGpuBoundLast = gpuBound;
                    }
                    else
                    {
                        _rtField.Compute(ambientLevel, sources, daylight, soften, nightFloor, ambientTint);
                    }

                    int bytes = _rtField.FineWidth * _rtField.FineHeight * 4;
                    if (!gpuBound)
                    {
                        // First GPU frame, a grid resize, or the CPU fallback:
                        // FillTexture also rebuilds the lazily-summed CPU field.
                        if (_rtFieldBytes == null || _rtFieldBytes.Length != bytes) _rtFieldBytes = new byte[bytes];
                        _rtField.FillTexture(_rtFieldBytes);
                    }
                    long f1 = RealtimeLightsDebug.Stamp();
                    fieldMs = RealtimeLightsDebug.Ms(f0, f1);

                    if (geometryChanged)
                    {
                        // Rebuild order: BeginGeometry -> SetField -> the
                        // land/static walk -> End, which uploads once.
                        long g0 = RealtimeLightsDebug.Stamp();
                        _rtTarget.BeginGeometry(view, _rtField.Ambient);
                        long g1 = RealtimeLightsDebug.Stamp();
                        SetRealtimeField(gpuBound);
                        long g2 = RealtimeLightsDebug.Stamp();
                        DrawRealtimeGeometry(zoom);
                        _rtTarget.End();
                        long g3 = RealtimeLightsDebug.Stamp();
                        fieldMs += RealtimeLightsDebug.Ms(g1, g2);
                        geometryMs = RealtimeLightsDebug.Ms(g0, g1) + RealtimeLightsDebug.Ms(g2, g3);
                    }
                    else
                    {
                        long v0 = RealtimeLightsDebug.Stamp();
                        _rtTarget.SetView(view, _rtField.Ambient);
                        viewMs = RealtimeLightsDebug.Ms(v0, RealtimeLightsDebug.Stamp());
                        long s0 = RealtimeLightsDebug.Stamp();
                        SetRealtimeField(gpuBound);
                        fieldMs += RealtimeLightsDebug.Ms(s0, RealtimeLightsDebug.Stamp());
                    }

                    _rtDrawn = true;
                    _rtFieldValid = true;
                    _rtLastLevel = ambientLevel;
                    _rtLastDaylight = daylight;
                    _rtLastSoften = soften;
                    _rtLastSourceCount = sources.Length;
                    sources.CopyTo(new Span<RealtimeLightField.Source>(_rtLastSources, 0, sources.Length));
                    _rtLastGridW = _rtField.Width;
                    _rtLastGridH = _rtField.Height;
                    _rtLastOriginX = _rtField.OriginX;
                    _rtLastOriginY = _rtField.OriginY;
                    _rtLastZoom = zoom;
                    if (geometryChanged) _rtGeometryBuilds++;
                }
                else
                {
                    // A throttled platform reuses the field, but the retained
                    // geometry still moves with the camera.
                    long v0 = RealtimeLightsDebug.Stamp();
                    _rtTarget.SetView(view, _rtField.Ambient);
                    viewMs = RealtimeLightsDebug.Ms(v0, RealtimeLightsDebug.Stamp());
                }

                // PORT DEVIATION (GUO): the field source (GPU compute or the CPU
                // bytes) must not flip while its inputs stay the same, and a
                // reach burst is a cache wipe, not the normal stale budget.
                LightFrameTrace.FieldGpu(_rtGpuBoundLast, _rtGpuField?.Failed ?? false);
                LightFrameTrace.Reach(_rtField.LastComputed, _rtField.CacheCount);
                // The field's Ambient is the final value after daylight and the
                // night floor; log it with the inputs that produced it.
                LightFrameTrace.AmbientInputs("classic", nightFloor, ambientPercent,
                    daylight, level, _rtField.Ambient);

                RealtimeLightsDebug.Record(new RealtimeLightsDebug.Budget(
                    _rtSourceCount, temporary, updateField ? _rtField.LastComputed : 0,
                    RealtimeLightsDebug.Ms(t0, t1), fieldMs, geometryMs, viewMs, uploadMs, gpuMs));
                double lightTotalMs = RealtimeLightsDebug.Ms(t0, t1);
                if (lightTotalMs > 20)
                {
                    GUO.Utility.FrameWatch.Note(
                        $"light field {_rtSourceCount} lights total={lightTotalMs:0}ms " +
                        $"field={fieldMs:0}ms geometry={geometryMs:0}ms");
                }
                if (RealtimeLightsDebug.DumpDue())
                {
                    RealtimeLightsDebug.WriteDump(RealtimeLightDump(sources));
                    // The light target as drawn last frame, beside the text dump.
                    RealtimeLightsDebug.WriteTargetImage(_rtTarget.Texture);
                }

                RealtimeLightTexture = _rtTarget.Texture;
                renderTargets.LightOverride = RealtimeLightTexture;
                renderTargets.LightOverrideAmbient = new Godot.Vector3(_rtField.Ambient.R, _rtField.Ambient.G, _rtField.Ambient.B);
                if (RealtimeLightsDebug.SwapWatch && RealtimeLightTexture != null)
                {
                    RealtimeLightsDebug.NoteTexture((long)RealtimeLightTexture.GetInstanceId(),
                        sources: fieldChanged, geometry: geometryChanged, origin: gridMoved);
                }

                if (Time.Ticks - _rtLogAt > 5000)
                {
                    _rtLogAt = Time.Ticks;
                    string line = $"[realtime-lights] grid={_rtField.Width}x{_rtField.Height} lights={_rtSourceCount} " +
                              $"range={ProfileManager.CurrentProfile?.SpeedModeLightRange ?? 0}% " +
                              $"bright={ProfileManager.CurrentProfile?.SpeedModeLightBrightness ?? 0}% " +
                              $"computed={_rtField.LastComputed} evicted={_rtField.LastEvicted} cached={_rtField.CacheCount} " +
                              $"quads={_rtTarget.LastQuads} sprites={_rtTarget.LastSprites} roofs={_rtRoofs} above={_rtAbove} darkQuads={_rtDarkQuads} faces={_rtWallFaces} fine={_rtField.FineScale} ambient={_rtField.Ambient} " +
                              $"rebuild={(geometryChanged ? 1 : 0)} rebuilds={_rtGeometryBuilds} " +
                              $"grid={RealtimeLightsDebug.Last.GridMs:0.00}ms field={RealtimeLightsDebug.Last.FieldMs:0.00}ms geometry={RealtimeLightsDebug.Last.GeometryMs:0.00}ms";
                    Log.Trace(line);
                    // The editor's World tab has no client log file: its console gets the line.
                    if (Engine.IsEditorHint()) GD.Print(line);
                }
            }
            catch (Exception e)
            {
                Log.Error($"[realtime-lights] frame failed, classic lighting this frame: {e.Message}");
                // PORT DEVIATION (GUO): never blank the light for a frame. The
                // target keeps the last geometry it committed (BeginGeometry no
                // longer clears the item; End does), so keep presenting it while
                // the inputs that failed are retried next frame. Only a frame
                // with no committed build at all falls back to classic.
                _rtFieldValid = false;
                if (_rtDrawn && _rtTarget is { IsBuilt: true })
                {
                    RealtimeLightTexture = _rtTarget.Texture;
                    renderTargets.LightOverride = RealtimeLightTexture;
                }
                else
                {
                    renderTargets.LightOverride = null;
                    RealtimeLightTexture = null;
                }
            }
            finally
            {
                _rtSourceCount = 0;
            _rtKeys.Clear();
                _lightCount = 0;
            }
        }

        /// <summary>
        /// ADR-0039 GPU field: create the pass once on a capable desktop. If it
        /// cannot run, every field call stays on the exact CPU path; the reason
        /// is logged once by the failed dispatch or here for web/mobile.
        /// </summary>
        private bool EnsureRealtimeGpuField()
        {
            if (_rtGpuTried) return _rtGpuField != null && !_rtGpuField.Failed;
            _rtGpuTried = true;
            if (!RealtimeLightFieldGpu.PlatformEligible || !RealtimeLightFieldGpu.DevicePresent
                || RealtimeLightFieldGpu.ForceCpu)
            {
                if (!_rtGpuFallbackLogged)
                {
                    _rtGpuFallbackLogged = true;
                    string line = RealtimeLightFieldGpu.ForceCpu
                        ? "[realtime-lights] field compute=cpu (" + RealtimeLightFieldGpu.ForceCpuKey + ")"
                        : "[realtime-lights] field compute=cpu (web/mobile or no RenderingDevice)";
                    Log.Trace(line);
                    GD.Print(line);
                }

                return false;
            }

            try
            {
                _rtGpuField = new RealtimeLightFieldGpu();
            }
            catch (Exception error)
            {
                _rtGpuField = null;
                if (!_rtGpuFallbackLogged)
                {
                    _rtGpuFallbackLogged = true;
                    string line = "[realtime-lights] field compute=cpu (GPU field setup failed: " + error.Message + ")";
                    Log.Warn(line);
                    GD.Print(line);
                }

                return false;
            }

            return true;
        }

        private static bool _rtGpuFallbackLogged;

        /// <summary>Bind the GPU field texture, or the exact CPU bytes as the fallback.</summary>
        private void SetRealtimeField(bool gpuBound)
        {
            if (gpuBound && _rtGpuField != null)
            {
                _rtTarget.SetFieldGpu(_rtGpuField.Texture, _rtField.OriginX, _rtField.OriginY,
                    _rtField.Width, _rtField.Height, _rtField.RoofAmbient);
                return;
            }

            _rtTarget.SetField(_rtFieldBytes, _rtField.FineWidth, _rtField.FineHeight,
                _rtField.OriginX, _rtField.OriginY, _rtField.Width, _rtField.Height, _rtField.RoofAmbient);
        }

        /// <summary>
        /// The light under a world-target pixel (the space of
        /// <c>SelectedObject.TranslatedMousePositionByViewport</c>): the tile, read at
        /// that tile's ground Z, and the field there. Null when the mode has no field.
        /// </summary>
        internal string RealtimeLightReadout(int pixelX, int pixelY)
        {
            if (_rtField == null || _rtField.Width <= 1) return null;
            float u = pixelX + _offset.X, v = pixelY + _offset.Y;
            int z = _world.Player?.Z ?? 0;
            (int x, int y) = RealtimeLightField.ScreenToTile(u, v, z);
            // The ground's height moves the diamond: settle on the tile whose ground Z it is.
            for (int i = 0; i < 3; i++)
            {
                int gz = _rtField.GroundZ(x, y);
                if (gz == z) break;
                z = gz;
                (x, y) = RealtimeLightField.ScreenToTile(u, v, z);
            }

            Godot.Color c = _rtField.Cell(x, y);
            short block = _rtField.BlockTop(x, y), cover = _rtField.CoverZ(x, y);
            return string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"pixel={pixelX},{pixelY} tile={x},{y},{z} light={c.R:0.000},{c.G:0.000},{c.B:0.000} " +
                $"block={(block == RealtimeLightField.NoBlock ? "-" : block.ToString())} " +
                $"cover={(cover == RealtimeLightField.NoBlock ? "-" : cover.ToString())} roofed={_rtField.IsRoofed(x, y)}");
        }

        /// <summary>The light dump for this frame: readouts, then the grid (visible chunks upper case).</summary>
        private string RealtimeLightDump(ReadOnlySpan<RealtimeLightField.Source> sources)
        {
            var visible = new HashSet<long>();
            foreach (Chunk chunk in _visibleChunks)
            {
                if (chunk != null && !chunk.IsDestroyed) visible.Add(((long)chunk.X << 32) | (uint)chunk.Y);
            }

            var inv = System.Globalization.CultureInfo.InvariantCulture;
            var mouse = SelectedObject.TranslatedMousePositionByViewport;
            int px = _world.Player?.X ?? int.MinValue, py = _world.Player?.Y ?? int.MinValue;
            var sb = new System.Text.StringBuilder();
            sb.AppendLine(string.Create(inv, $"# realtime-lights dump ticks={Time.Ticks} level={RealtimeAmbientLevel():0.000} offset={_offset.X},{_offset.Y} maxZ={_maxZ}"));
            sb.Append("# mouse ").AppendLine(RealtimeLightReadout(mouse.X, mouse.Y));
            if (_world.Player != null)
            {
                Godot.Color pc = _rtField.Cell(px, py);
                sb.AppendLine(string.Create(inv, $"# player tile={px},{py},{_world.Player.Z} light={pc.R:0.000},{pc.G:0.000},{pc.B:0.000}"));
            }
            sb.Append("# profiles ").AppendLine(RealtimeLightProfiles.Current.Source);
            sb.Append(_rtField.DumpAscii(sources, (x, y) => visible.Contains(((long)(x >> 3) << 32) | (uint)(y >> 3)), px, py));
            return sb.ToString();
        }

        /// <summary>
        /// The classic grey for this frame: the shard's levels with the profile's
        /// Light level override applied as the packet handler applies it, so the
        /// override also holds where no light packet has arrived (the editor's world).
        /// </summary>
        private float RealtimeAmbientLevel()
        {
            var profile = ProfileManager.CurrentProfile;
#if GUO_LABS
            // PORT DEVIATION (GUO): local lighting test clock never edits shard state.
            if (GUO.Labs.LightingClock.LightingTestClock.TryBrightness(profile, out float localBrightness)) return localBrightness;
#endif
            int overall = _world.Light.Overall;
            int personal = _world.Light.Personal;
            if (profile != null && profile.UseCustomLightLevel)
            {
                overall = profile.LightLevelType == 1 ? Math.Min(overall, profile.LightLevel) : profile.LightLevel;
            }

            // IsometricLight.Recalculate: 0 is full light, 30 the darkest, with a remainder.
            return Math.Max(personal, 32 - overall) * 0.03125f;
        }

        /// <summary>Ground, blockers and roofs from the visible chunks (plus a margin). True when it rebuilt.</summary>
        private bool BuildRealtimeGrid()
        {
            int minCx = int.MaxValue, minCy = int.MaxValue, maxCx = int.MinValue, maxCy = int.MinValue;
            foreach (Chunk chunk in _visibleChunks)
            {
                if (chunk == null || chunk.IsDestroyed) continue;
                minCx = Math.Min(minCx, chunk.X); maxCx = Math.Max(maxCx, chunk.X);
                minCy = Math.Min(minCy, chunk.Y); maxCy = Math.Max(maxCy, chunk.Y);
            }

            if (minCx == int.MaxValue) return false;

            int originX = minCx * 8 - RtMargin;
            int originY = minCy * 8 - RtMargin;
            int width = Math.Min(RtMaxSide, (maxCx - minCx + 1) * 8 + RtMargin * 2);
            int height = Math.Min(RtMaxSide, (maxCy - minCy + 1) * 8 + RtMargin * 2);

            // PORT DEVIATION (GUO): the walk below is the expensive half of the
            // grid and it used to run every frame. Rebuild only when the
            // loaded chunk content or the bounds changed, or the slow force
            // fires. ObjectsVersion is deliberately not used: it bumps for
            // every walking mobile, which rebuilt the grid and the retained
            // geometry most frames while moving.
            static ulong Mix(ulong h, int value) => unchecked((h ^ (uint)value) * 1099511628211UL);
            ulong version = 14695981039346656037UL;
            version = Mix(version, _world.MapIndex);
            version = Mix(version, originX);
            version = Mix(version, originY);
            version = Mix(version, width);
            version = Mix(version, height);
            for (int cy = originY >> 3; cy <= (originY + height - 1) >> 3; cy++)
            {
                for (int cx = originX >> 3; cx <= (originX + width - 1) >> 3; cx++)
                {
                    Chunk chunk = _world.Map.GetChunk(cx * 8, cy * 8, false);
                    if (chunk == null || chunk.IsDestroyed) continue;
                    version = Mix(version, chunk.X);
                    version = Mix(version, chunk.Y);
                    version = Mix(version, chunk.Mesh.Land.ContentStamp);
                    version = Mix(version, chunk.Mesh.Statics.ContentStamp);
                }
            }

            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            bool forced = _rtGridVersion != ulong.MaxValue && now >= _rtNextGridForce;
            if (!forced && version == _rtGridVersion
                && _rtGridOriginX == originX && _rtGridOriginY == originY
                && _rtGridW == width && _rtGridH == height)
            {
                return false;
            }

            _rtNextGridForce = now + RtGridForceTicks;
            _rtGridVersion = version;
            _rtGridOriginX = originX;
            _rtGridOriginY = originY;
            _rtGridW = width;
            _rtGridH = height;

            _rtField.Begin(originX, originY, width, height);

            // The margin chunks are read straight from the map (loaded ones
            // only, never loading on the light's account).
            int c0x = (originX >> 3), c1x = ((originX + width - 1) >> 3);
            int c0y = (originY >> 3), c1y = ((originY + height - 1) >> 3);
            for (int cy = c0y; cy <= c1y; cy++)
            {
                for (int cx = c0x; cx <= c1x; cx++)
                {
                    Chunk chunk = _world.Map.GetChunk(cx * 8, cy * 8, false);
                    if (chunk == null || chunk.IsDestroyed) continue;
                    FillRealtimeChunk(chunk);
                }
            }
            return true;
        }

        private void FillRealtimeChunk(Chunk chunk)
        {
            ref var statics = ref Client.Game.UO.FileManager.TileData.StaticData;
            for (int y = 0; y < 8; y++)
            {
                for (int x = 0; x < 8; x++)
                {
                    int tx = chunk.X * 8 + x, ty = chunk.Y * 8 + y;
                    sbyte groundZ = 0;
                    // PORT DEVIATION (GUO): a window is an opening. The wall
                    // pieces around it would otherwise block the light line, so
                    // a candle outside could not light the interior. Treat a
                    // window tile as see-through for the reach grid.
                    bool windowTile = false;
                    for (GameObject probe = chunk.Tiles[x, y]; probe != null; probe = probe.TNext)
                    {
                        if (probe is Static or Multi && probe.Graphic < statics.Length)
                        {
                            ref StaticTiles pd = ref statics[probe.Graphic];
                            if (pd.IsDoor || LightOpenings.IsLightWindow(pd.IsWindow, pd.Name))
                            {
                                windowTile = true;
                                break;
                            }
                        }
                    }
                    for (GameObject obj = chunk.Tiles[x, y]; obj != null; obj = obj.TNext)
                    {
                        switch (obj)
                        {
                            case Land land:
                                groundZ = land.AverageZ;
                                break;
                            case Static or Multi:
                            {
                                ushort graphic = obj.Graphic;
                                if (graphic >= statics.Length) break;
                                ref StaticTiles data = ref statics[graphic];
                                if (data.IsRoof && obj.Z > groundZ)
                                {
                                    _rtField.SetRoof(tx, ty, obj.Z);
                                }
                                else if (data.IsSurface && data.Height < 4 && obj.Z >= groundZ + RealtimeLightField.UpperFloorZ)
                                {
                                    // An upper storey's floor (or a flat rooftop): covers
                                    // and shades what is under it, as a roof does.
                                    _rtField.SetRoof(tx, ty, obj.Z, roofFlag: false);
                                }
                                if (!windowTile && RealtimeLightField.Blocks(data.IsWall, data.IsImpassable, data.IsDoor,
                                        LightOpenings.IsLightWindow(data.IsWindow, data.Name), data.Height))
                                {
                                    // A wall stands on a line of its tile, read from
                                    // its art; light reaches each side of it, not
                                    // through it. Anything else blocks its whole tile.
                                    WallFaces faces = data.IsWall ? WallFaces.For(graphic) : default;
                                    if (faces.Count == 0)
                                    {
                                        _rtField.AddBlocker(tx, ty, obj.Z + data.Height);
                                    }
                                    else
                                    {
                                        _rtField.AddEdge(tx, ty, faces.First.AlongX, faces.First.Offset, obj.Z + data.Height);
                                        if (faces.Count > 1) _rtField.AddEdge(tx, ty, faces.Second.AlongX, faces.Second.Offset, obj.Z + data.Height);
                                    }
                                }
                                break;
                            }
                        }
                    }
                    _rtField.SetGround(tx, ty, groundZ);
                }
            }
        }

        /// <summary>
        /// The cursor-light point in tile units: the held hovered target's tile
        /// plus its walking offset through the same isometric projection
        /// RecordRealtimeLight uses. The pool follows the sprite's sub-tile
        /// position instead of teleporting a whole tile.
        ///
        /// The hover pick is rebuilt during the render-list gather, not on every
        /// drawn frame: FillGameObjectList reuses the list untouched while
        /// nothing structural moves, and DrawWorld clears SelectedObject every
        /// frame. A cached frame therefore reports no hovered object even while
        /// the mouse sits on one. Treating that as "nothing hovered" removed the
        /// light on the cached frames and put it back on the next gather — the
        /// cursor light blinked at the gather rate whenever the mouse moved.
        ///
        /// Only a frame whose gather ran may change the decision. A held target
        /// must be the pick for three frames before the light moves to it (the
        /// gather clock, so a flip cannot alternate it), and a fresh null pick
        /// must repeat before the target is let go, so one flaky pick cannot
        /// blink the light. Moving onto empty ground still clears it.
        /// </summary>
        private bool TryRealtimeCursorPoint(out float x, out float y)
        {
            x = 0f;
            y = 0f;
            var self = _world?.Player;
            if (self == null)
            {
                return false;
            }

            ulong frame = Engine.GetProcessFrames();
            // PORT DEVIATION (GUO): "not asked" is not "none". See the summary.
            bool pickFresh = _gatherFrame == frame;
            var hovered = pickFresh ? SelectedObject.Object as GameObject : null;
            if (hovered != null && (Math.Abs(hovered.X - self.X) > 40 || Math.Abs(hovered.Y - self.Y) > 40))
            {
                hovered = null; // stale pick far from the player
            }

            bool present = _rtCursorHold.Update(pickFresh, hovered, frame, out bool accepted);
            var target = present ? _rtCursorHold.Target as GameObject : null;
            if (target != null && target.IsDestroyed)
            {
                _rtCursorHold.Reset();
                target = null;
            }

            // The pick line is only meaningful when the pick was rebuilt; a
            // cached frame would otherwise log raw=none every frame.
            if (pickFresh) LightFrameTrace.CursorPick(hovered, target ?? self, accepted, frame, self);

            if (target == null || ReferenceEquals(target, self))
            {
                x = self.X;
                y = self.Y;
                return true;
            }

            // PORT DEVIATION (GUO): follow the mouse, not just the hovered
            // object's tile. The object's tile is the anchor; the mouse's
            // screen offset from that object converts to sub-tile units
            // (one tile is 22 px per axis, so the isometric inverse is
            // (dx+dy)/44 and (dy-dx)/44). A one-pixel mouse move now moves
            // the light instead of waiting for a tile snap.
            GUO.Compat.Point mouse = Camera.MouseToWorldPosition();
            float dx = mouse.X - target.RealScreenPosition.X;
            float dy = mouse.Y - target.RealScreenPosition.Y;
            x = target.X + (dx + dy) / 44f;
            y = target.Y + (dy - dx) / 44f;
            return true;
        }

        /// <summary>
        /// One cursor-light update per frame, before either light path consumes
        /// the sources. It used to live in both paths; a second call in the same
        /// frame made the pick hysteresis count calls instead of frames.
        /// </summary>
        private void UpdateRealtimeCursorLight()
        {
            if (!(UseRealtimeLights || UseSpeedLights))
            {
                RealtimeLightEffects.ClearCursor();
                LightFrameTrace.CursorSource(false, 0f, 0f, 0, 3, 0f);
                return;
            }

            var profile = ProfileManager.CurrentProfile;
            if (profile == null || !profile.CursorLight)
            {
                RealtimeLightEffects.ClearCursor();
                LightFrameTrace.CursorSource(false, 0f, 0f, 0, 3, 0f);
                return;
            }

            if (TryRealtimeCursorPoint(out float px, out float py)
                && _rtCursorHold.Target is GameObject hovered
                && !ReferenceEquals(hovered, _world.Player))
            {
                // PORT DEVIATION (GUO): Cursor light height is an offset ABOVE the
                // hovered terrain, not an absolute Z. The profile value is the
                // distance from the ground under the cursor to the flame.
                int height = Math.Clamp(profile.CursorLightHeight, 0, 64);
                // The hovered object stands on the terrain, so its own base Z is
                // the height the cursor light is measured from; the field's ground
                // is the fallback when there is no object.
                int ground = hovered != null
                    ? hovered.Z
                    : _rtField?.GroundZ((int)MathF.Floor(px), (int)MathF.Floor(py)) ?? 0;
                int cursorZ = ground + height;
                RealtimeLightEffects.SetCursor(px, py, cursorZ, 3,
                    new Color(1f, 0.94f, 0.82f), LightCurve.E, 0.9f);
                LightFrameTrace.CursorSource(true, px, py, cursorZ, 3, 0.9f);
            }
            else
            {
                // PORT DEVIATION (GUO): no cursor light over the player. It used
                // to fall back to the player's tile, duplicating a held candle
                // (or the player's own light) with a second source at the same
                // tile — the two then alternated, which read as the cursor
                // light flickering against the candle. The cursor light is for
                // the hovered object only.
                RealtimeLightEffects.ClearCursor();
                LightFrameTrace.CursorSource(false, 0f, 0f, 0, 3, 0f);
            }
        }

        /// <summary>
        /// Whether two source spans are the same field input. Raw sub-tile
        /// offsets and fade energies matter (the reach cache quantizes the
        /// offset, but the falloff does not); the custom curve is shared by
        /// reference from the profile table.
        /// </summary>
        private static bool SameRealtimeSources(
            ReadOnlySpan<RealtimeLightField.Source> a, ReadOnlySpan<RealtimeLightField.Source> b)
        {
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
            {
                ref readonly var s = ref a[i];
                ref readonly var t = ref b[i];
                if (s.X != t.X || s.Y != t.Y || s.Z != t.Z || s.Radius != t.Radius
                    || s.Curve != t.Curve || s.Energy != t.Energy || s.Id != t.Id
                    || s.OffsetX != t.OffsetX || s.OffsetY != t.OffsetY
                    || s.Color.R != t.Color.R || s.Color.G != t.Color.G || s.Color.B != t.Color.B
                    || !ReferenceEquals(s.CustomCurve, t.CustomCurve))
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>
        /// The land as world-anchored quads and the statics as masked sprites,
        /// each pixel lit from the field at its world point. Called only on a
        /// geometry rebuild: <see cref="RealtimeLightTarget.BeginGeometry"/>
        /// has cleared the lists and the field is set.
        /// </summary>
        private void DrawRealtimeGeometry(float zoom)
        {
            _rtSprites.Clear();
            _rtRoofs = 0;
            _rtAbove = 0;
            _rtDarkQuads = 0;
            _rtWallFaces = 0;
            ref var statics = ref Client.Game.UO.FileManager.TileData.StaticData;

            // Light receivers must include cached chunk terrain and GPU
            // statics. Neither is guaranteed to appear in RenderLists' loose
            // tile lists or sorted world queue. Keep this traversal independent
            // of the world's submission backend and its cover-land duplicates.
            foreach (Chunk chunk in _visibleChunks)
            {
                if (chunk == null || chunk.IsDestroyed) continue;
                for (int y = 0; y < 8; y++)
                {
                    for (int x = 0; x < 8; x++)
                    {
                        for (GameObject obj = chunk.Tiles[x, y]; obj != null; obj = obj.TNext)
                        {
                            if (obj is Land land)
                            {
                                // Light-independent: the retained quads must
                                // serve every frame until the next structural
                                // change, so a light's reach cannot decide them.
                                if (RealtimeLandVisible(land, zoom)) AddRealtimeLand(land);
                                continue;
                            }

                            if (!RealtimeSpriteCandidate(obj, zoom, statics)) continue;

                            // The world's own depth (ADR-0001: one computation), so
                            // a roof covers the furniture under it here as it does there.
                            _rtSprites.Add((obj.CalculateDepthZ(), obj));
                        }
                    }
                }
            }

            // Back to front, in the world's draw order.
            _rtSprites.Sort(static (a, b) => a.key.CompareTo(b.key));
            foreach (var (_, obj) in _rtSprites)
            {
                ref readonly SpriteInfo art = ref Client.Game.UO.Arts.GetArt(obj.Graphic);
                if (art.Texture == null) continue;
                AddRealtimeSprite(obj, in art, ref statics[obj.Graphic]);
            }
        }

        /// <summary>
        /// A land tile the retained target keeps. Generous, plus
        /// <see cref="RtRetainMargin"/>: a hill's corners sit well above its
        /// tile's own Z, and the quads must still cover the view after the
        /// camera moves within the same visible chunk set.
        /// </summary>
        private bool RealtimeLandVisible(Land land, float zoom)
        {
            int ly = ((land.X + land.Y) * 22 - (land.Z << 2)) - _offset.Y - 22;
            int lx = ((land.X - land.Y) * 22) - _offset.X - 22;
            return ly >= -(320 + RtRetainMargin)
                && ly <= _rtTarget.Height / zoom + 120 + RtRetainMargin
                && lx >= -(120 + RtRetainMargin)
                && lx <= _rtTarget.Width / zoom + 120 + RtRetainMargin;
        }

        /// <summary>Whether <paramref name="obj"/> gets a retained light sprite (the pass's own filters).</summary>
        private bool RealtimeSpriteCandidate(GameObject obj, float zoom, StaticTiles[] statics)
        {
            if (obj is not (Static or Multi or Item) || !obj.AllowedToDraw || obj.Z >= _maxZ)
            {
                return false;
            }

            ushort graphic = obj.Graphic;
            if (graphic >= statics.Length) return false;
            ref StaticTiles data = ref statics[graphic];
            if (_noDrawRoofs && data.IsRoof) return false;

            // Under drawn cover (a roof, an upper floor below the
            // view's cut) the world shows the cover, not what is
            // beneath; no light sprite for that (walls keep theirs:
            // their outer face shows). Standing on the cover is not
            // under it, and a viewer under it sees no cover at all.
            if (!data.IsWall && !data.IsRoof)
            {
                short coverZ = _rtField.CoverZ(obj.X, obj.Y);
                bool coverDrawn = coverZ != RealtimeLightField.NoBlock && coverZ < _maxZ
                    && !(_noDrawRoofs && _rtField.CoverIsRoofFlag(obj.X, obj.Y));
                if (coverDrawn && obj.Z < coverZ) return false;
            }

            // Light-independent: a retained sprite serves every frame until
            // the next structural change, so a light's current reach cannot
            // exclude it. The field shader decides the actual light per pixel;
            // the ambient clear covers tiles outside every light.
            // Only what the target can show, plus the retention margin.
            int sy = ((obj.X + obj.Y) * 22 - (obj.Z << 2)) - _offset.Y - 22;
            int sx = ((obj.X - obj.Y) * 22) - _offset.X - 22;
            int margin = 220 + RtRetainMargin;
            return !(sy < -margin || sy > _rtTarget.Height / zoom + margin
                || sx < -margin || sx > _rtTarget.Width / zoom + margin);
        }

        /// <summary>Where a wall face's light is read: this far in front of its line, in tiles (clear of the samples behind it).</summary>
        private const float RtFaceFront = 0.3f;

        /// <summary>
        /// One static's sprite. A roof, or anything above every light on its
        /// tile, is flat roof ambient. A wall, window or door is lit along its
        /// visible face (<see cref="WallFaces"/>): each column reads the field
        /// just in front of the face at that point, so the face takes the light
        /// on its own side of the wall with the ground's falloff, and a corner
        /// piece is two quads. Anything else reads the field across its tile.
        /// Every pixel then fades toward the roof ambient with its height.
        /// </summary>
        private void AddRealtimeSprite(GameObject obj, in SpriteInfo art, ref StaticTiles sdata)
        {
            // World-anchored pixels: the retained item transform applies the
            // camera (view * (world - offset)), so no offset is subtracted here.
            int sx = ((obj.X - obj.Y) * 22) - 22;
            int sy = ((obj.X + obj.Y) * 22 - (obj.Z << 2)) - 22;
            int w = art.UV.Width, h = art.UV.Height;
            // DrawStatic's placement: centred on the tile, bottom at its base.
            int px = sx + 22 - (w >> 1);
            int py = sy + 44 - h;
            Rect2 source = art.UV.ToGodotF();

            bool roof = sdata.IsRoof;
            // Part of the cover over its tile (a roof piece without the roof
            // flag, an upper floor's edge): the light under it does not reach it.
            short coverZ = _rtField.CoverZ(obj.X, obj.Y);
            bool cover = !sdata.IsWall && !sdata.IsWindow && !sdata.IsDoor
                && coverZ != RealtimeLightField.NoBlock && obj.Z >= coverZ;
            if (roof || cover || _rtField.IsAboveLight(obj.X, obj.Y, obj.Z))
            {
                if (roof) _rtRoofs++;
                else _rtAbove++;
                Color flat = RealtimeLightTarget.Flat();
                _rtTarget.AddSprite(new Rect2(px, py, w, h), art.Texture, source, flat, flat, flat, flat);
                return;
            }

            WallFaces faces = sdata.IsWall || sdata.IsWindow || sdata.IsDoor ? WallFaces.For(obj.Graphic) : default;
            bool flatGround = sdata.Height < 4 && !sdata.IsWall && !sdata.IsRoof && !sdata.IsFoliage;
            if (faces.Count == 0)
            {
                AddRealtimeQuad(obj, art.Texture, source, px, py, sx, sy, 0, w, w, h,
                    default, false, flatGround);
                return;
            }

            _rtWallFaces += faces.Count;
            AddRealtimeQuad(obj, art.Texture, source, px, py, sx, sy, faces.First.From, faces.First.To, w, h, faces.First, true);
            if (faces.Count > 1)
            {
                AddRealtimeQuad(obj, art.Texture, source, px, py, sx, sy, faces.Second.From, faces.Second.To, w, h, faces.Second, true);
            }
        }

        /// <summary>Columns [from, to) of a sprite as one quad, each corner carrying its world point and height.</summary>
        private void AddRealtimeQuad(GameObject obj, Texture2D texture, Rect2 source, int px, int py, int sx, int sy,
            int from, int to, int w, int h, in WallFaces.Face face, bool isFace, bool flatGround = false)
        {
            if (to <= from) return;
            float su = source.Size.X / w;
            var rect = new Rect2(px + from, py, to - from, h);
            var src = new Rect2(source.Position.X + from * su, source.Position.Y, (to - from) * su, source.Size.Y);
            float x0 = px + from - sx, x1 = px + to - sx, y0 = py - sy, y1 = py + h - sy;
            _rtTarget.AddSprite(rect, texture, src,
                RealtimeVertex(obj, x0, y0, in face, isFace, flatGround),
                RealtimeVertex(obj, x1, y0, in face, isFace, flatGround),
                RealtimeVertex(obj, x1, y1, in face, isFace, flatGround),
                RealtimeVertex(obj, x0, y1, in face, isFace, flatGround));
        }

        /// <summary>
        /// A sprite corner at tile-box pixel (bx, by): the world point its column
        /// stands on and its height above that point's base. On a face the point
        /// is on the face's line, pushed <see cref="RtFaceFront"/> to the side the
        /// camera sees; off a face it is on the line across the tile's middle.
        /// A flat ground static samples the field at its base plane, not up the
        /// sprite's art height, so a cave floor is lit by the floor's light.
        /// </summary>
        private Color RealtimeVertex(GameObject obj, float bx, float by, in WallFaces.Face face, bool isFace, bool flatGround = false)
        {
            // Box: top corner (22, 0) is world (x, y); X - 22 = 22 (dx - dy), Y = 22 (dx + dy).
            float across = (bx - 22f) / 22f;
            // Standing above the ground (a gable, an upper wall): that much
            // higher above the light's floor, in pixels (4 per Z).
            float lift = Math.Max(0, obj.Z - _rtField.GroundZ(obj.X, obj.Y)) * 4f;
            if (!isFace)
            {
                float height = flatGround ? lift : 44f - by + lift;
                return _rtTarget.At(obj.X + (1f + across) * 0.5f, obj.Y + (1f - across) * 0.5f, height);
            }

            if (face.AlongX)
            {
                float dy = face.Offset;
                return _rtTarget.At(obj.X + across + dy, obj.Y + dy + RtFaceFront, bx + face.K - by + lift);
            }

            float dx = face.Offset;
            return _rtTarget.At(obj.X + dx + RtFaceFront, obj.Y + dx - across, face.K - bx - by + lift);
        }

        private void AddRealtimeLand(Land land)
        {
            int x = land.X, y = land.Y;
            // World-anchored pixels (see AddRealtimeSprite).
            int sx = ((x - y) * 22) - 22;
            Vector2 top, right, bottom, left;
            if (land.IsStretched)
            {
                // The chunk mesh's stretched quad: corners at their own Z.
                int y0 = ((x + y) * 22) - 22;
                top = new Vector2(sx + 22, y0 - land.YOffsets.Top);
                right = new Vector2(sx + 44, y0 + 22 - land.YOffsets.Right);
                left = new Vector2(sx, y0 + 22 - land.YOffsets.Left);
                bottom = new Vector2(sx + 22, y0 + 44 - land.YOffsets.Bottom);
            }
            else
            {
                int sy = ((x + y) * 22 - (land.Z << 2)) - 22;
                top = new Vector2(sx + 22, sy);
                right = new Vector2(sx + 44, sy + 22);
                bottom = new Vector2(sx + 22, sy + 44);
                left = new Vector2(sx, sy + 22);
            }

            if (_rtField.Cell(x, y).R < 0.05f) _rtDarkQuads++;
            // Each corner is its world point: the shader reads the field per pixel.
            _rtTarget.AddLand(top, right, bottom, left,
                _rtTarget.At(x, y), _rtTarget.At(x + 1, y), _rtTarget.At(x + 1, y + 1), _rtTarget.At(x, y + 1));
        }

        /// <summary>A light's tint: the classic light palette, or the hue when the offer is hued.</summary>
        private static Godot.Color RealtimeLightColor(ushort color, bool isHue)
        {
            if (color == 0) return RealtimeLightField.WarmLight;

            if (isHue)
            {
                var hues = Client.Game?.UO?.FileManager?.Hues;
                if (hues?.HuesRange != null && color < hues.HuesCount)
                {
                    int c = color - 1;
                    int g = c >> 3;
                    int e = c % 8;
                    if (g >= 0 && g < hues.HuesRange.Length)
                    {
                        uint c32 = HuesHelper.Color16To32(hues.HuesRange[g].Entries[e].ColorTable[16]);
                        return new Godot.Color((c32 & 0xFF) / 255f, ((c32 >> 8) & 0xFF) / 255f, ((c32 >> 16) & 0xFF) / 255f);
                    }
                }
                return Colors.White;
            }

            // The light-shader palette (LightColors.MakeDefaultShaders): the tint only.
            uint rgb = color switch
            {
                1 => 0x00FF00, 2 => 0x7F7FFF, 6 => 0xFF00FF, 10 => 0x3F3FFF, 20 => 0x00FF00,
                30 => 0xFF7F00, 31 => 0xFF7F00, 32 => 0xFF00FF, 40 => 0xFF0000,
                50 => 0xFFFF00, 60 => 0xFFFF00, 61 => 0xFFFF00, _ => 0xFFFFFF,
            };
            return new Godot.Color(((rgb >> 16) & 0xFF) / 255f, ((rgb >> 8) & 0xFF) / 255f, (rgb & 0xFF) / 255f);
        }
    }
}
