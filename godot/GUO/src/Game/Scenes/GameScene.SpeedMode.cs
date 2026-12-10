// SPDX-License-Identifier: BSD-2-Clause
using Godot;
using System;
using System.Collections.Generic;
using GUO.Configuration;
using GUO.Game.GameObjects;
using GUO.Game.Managers;
using GUO.Renderer;
using GUO.Renderer.Lights;
using GUO.Renderer.SpeedMode;
using GUO.Renderer.SpeedMode.Shadows;

namespace GUO.Game.Scenes;

internal partial class GameScene
{
    private SpeedLightFrame _speedLights;
    // PORT DEVIATION (GUO): -lightstats readout of the frame the renderer got.
    internal int SpeedLightCount => _speedLights?.Count ?? 0;
    internal int SpeedLightLastX => _speedLights is { Count: > 0 } f ? f.Lights[f.Count - 1].Source.X : -1;
    internal int SpeedLightLastY => _speedLights is { Count: > 0 } f ? f.Lights[f.Count - 1].Source.Y : -1;
    // PORT DEVIATION (GUO): chunk census for -profile (gump-paced, not per frame).
    internal int LiveChunkCount
    {
        get
        {
            if (_world?.Map == null) return 0;
            int n = 0;
            foreach (var _ in _world.Map.GetUsedChunks()) n++;
            return n;
        }
    }
    private ulong _cursorLightMs;    // PORT DEVIATION (GUO): largest shaded light quad, in screen pixels.
    private const float MaxLightPixelRadius = 420f;
    // PORT DEVIATION (GUO): one entry per emitting object per frame, so the
    // chunk scan and the draw-time offers cannot add the same light twice.
    private readonly HashSet<long> _rtKeys = new();
    private bool _lightStatsAutoOpened;
    private Texture2D _speedLightOverride;
#if DEBUG
    internal int SpeedAmbientProbeTerm;
#endif
    internal int SpeedLightOfferCount=>_speedLights?.Count??0;
    // PORT DEVIATION (GUO): read-only snapshot for the -lightstats overlay.
    internal readonly record struct SpeedLightDebugInfo(int Offers,int OriginX,int OriginY,
        float AmbR,float AmbG,float AmbB,float RoofShare,int Soften,bool AtlasValid);
    internal readonly record struct SpeedLightDebugEntry(int X,int Y,int Z,int Radius,float Energy,
        int ReachSide,int ReachScale,int ShadowRow,float PixelRadius);
    internal SpeedLightDebugInfo GetSpeedLightDebug()
    {
        SpeedLightFrame f=_speedLights;
        return f==null ? default : new(SpeedLightOfferCount,f.Origin.X,f.Origin.Y,
            f.Ambient.X,f.Ambient.Y,f.Ambient.Z,f.RoofShare,f.Soften,f.LampShadowAtlas.IsValid);
    }
    internal void GetSpeedLightDebugEntries(List<SpeedLightDebugEntry> into)
    {
        into.Clear();
        SpeedLightFrame f=_speedLights;
        if(f==null) return;
        int n=Math.Min(f.Count,8);
        for(int i=0;i<n;i++)
        {
            ref SpeedLightFrame.Entry e=ref f.Lights[i];
            into.Add(new(e.Source.X,e.Source.Y,e.Source.Z,e.Source.Radius,e.Source.Energy,
                e.Reach?.Side??0,e.Reach?.Scale??0,e.ShadowRow,e.PixelRadius));
        }
    }
    internal bool UseSpeedLights=>SpeedModeDebug.Active && _world.InGame
        && !(_world.Player.IsDead && ProfileManager.CurrentProfile.EnableBlackWhiteEffect);
    // PORT DEVIATION (GUO): reach cache aging readout (-lightstats). A burst of
    // recomputes is the old whole-cache wipe; it must stay at the live source
    // count, not every lamp at once.
    internal int SpeedReachCached => _rtField?.SpeedCacheCount ?? 0;
    internal int SpeedReachLastComputed => _rtField?.LastComputed ?? 0;
    internal int SpeedReachLastEvicted => _rtField?.LastEvicted ?? 0;
    // Other slice adapters implement these in their own GameScene partial.
    partial void PrepareSpeedLightInputs(SpeedLightFrame frame);
    partial void PrepareSpeedShadowInputs(SpeedLightFrame frame,UltimaBatcher2D batcher,Transform2D matrix);
    partial void DisposeSpeedShadows();
    partial void ClearSpeedLightTarget(UltimaBatcher2D batcher);
    // PORT DEVIATION (GUO): every light emits a second one this many UO Z
    // above it. Two heights break the single-point polar shadow's hard spokes:
    // one emitter's wall cut falls where the other's does not. The pair shares
    // the light's energy so the scene keeps its brightness.
    private const int SecondaryLightZ = 38;
    private const float SecondaryLightShare = 0.5f;
    // Experiment switch: the twin emitter is OFF for the isolation pass.
    // Only one light per source, full energy, so the shadow is unambiguous.
    private const bool DualEmitter = false;
    // PORT DEVIATION (GUO): nearby light scan. Uses a fixed tile radius around
    // the player rather than the view's chunk list, so light emission does not
    // depend on zoom, culling or whether the lamp itself was drawn.
    private const int LightScanRadius = 24;

    private void CollectChunkLightSources()
    {
        var player = _world?.Player;
        var map = _world?.Map;
        if (player == null || map == null)
        {
            return;
        }

        int minX = player.X - LightScanRadius, maxX = player.X + LightScanRadius;
        int minY = player.Y - LightScanRadius, maxY = player.Y + LightScanRadius;
        for (int y = minY; y <= maxY; y++)
        for (int x = minX; x <= maxX; x++)
        {
            for (var o = map.GetTile(x, y); o != null; o = o.TNext)
            {
                if (o is Static st && st.ItemData.IsLight)
                {
                    AddLightSourceOnly(st);
                }
                else if (o is Multi mu && mu.ItemData.IsLight)
                {
                    AddLightSourceOnly(mu);
                }
                else if (o is Item it && it.ItemData.IsLight)
                {
                    AddLightSourceOnly(it);
                }
            }
        }
    }

    private void AddLightSourceOnly(GUO.Game.GameObjects.GameObject obj)
    {
        ushort graphic = obj.Graphic;

        if (ProfileManager.CurrentProfile?.SpeedModeWindowLight == false)
        {
            try
            {
                var windows = Renderer.SpeedMode.WindowLight.WindowLightTable.BuiltIn;
                ref var statics = ref Client.Game.UO.FileManager.TileData.StaticData;
                static bool IsWindowName(ref GUO.Assets.StaticTiles data)
                    => data.Name != null && data.Name.Contains("window", StringComparison.OrdinalIgnoreCase);

                // The offer itself.
                if (windows.ContainsKey(graphic)) return;
                if (obj is Static or Multi && graphic < statics.Length && IsWindowName(ref statics[graphic])) return;

                // The shard's window lamps usually sit on a window tile, so the
                // whole tile decides: any window object there suppresses it.
                for (var o = _world.Map.GetTile(obj.X, obj.Y); o != null; o = o.TNext)
                {
                    if (o is Static or Multi && o.Graphic < statics.Length
                        && (windows.ContainsKey(o.Graphic) || IsWindowName(ref statics[o.Graphic])))
                    {
                        return;
                    }
                }
            }
            catch
            {
            }
        }

        var light = new LightData();
        if (graphic >= 0x3E02 && graphic <= 0x3E0B
            || graphic >= 0x3914 && graphic <= 0x3929
            || graphic == 0x0B1D)
        {
            light.ID = 2;
        }
        else if (obj is Item item)
        {
            light.ID = item.LightID;
        }
        else
        {
            light.ID = obj switch
            {
                Static st => (byte)st.ItemData.LightIndex,
                Multi mu => (byte)mu.ItemData.LightIndex,
                _ => (byte)0,
            };
        }

        RecordRealtimeLight(obj, graphic, ref light);
    }

    private void OnSpeedLightClear(UltimaBatcher2D batcher)=>ClearSpeedLightTarget(batcher);

    // PORT DEVIATION (GUO): ADR-0048. Match the camera's existing walking and
    // peek offsets, then select the integer tile containing its centre.
    // Snapshot once before capture; every consumer gets that same origin.
    private Vector2I SpeedModeCameraOrigin()
    {
        var player=_world.Player;
        var peek=Camera.Offset;
        return Renderer.SpeedMode.SpeedModeBindings.CameraOrigin(player.X,player.Y,
            player.Offset.X,player.Offset.Y,peek.X,peek.Y,Camera.Zoom);
    }

    // PORT DEVIATION (GUO): stable, total light-source order for the frame.
    // Identity first (tile, height, radius, curve), then the offer's stable id,
    // never the order the offers happened to arrive in. Without the id tie-break
    // two offers at the same tile and radius sort arbitrarily, and a consumer
    // that fuses across frames (the shadow selection's previous set) can see the
    // same lamps in a different order.
    private static readonly Comparison<RealtimeLightField.Source> RtSourceOrder = static (a, b) =>
    {
        int c = a.X.CompareTo(b.X); if (c != 0) return c;
        c = a.Y.CompareTo(b.Y); if (c != 0) return c;
        c = a.Z.CompareTo(b.Z); if (c != 0) return c;
        c = a.Radius.CompareTo(b.Radius); if (c != 0) return c;
        c = a.Curve.CompareTo(b.Curve); if (c != 0) return c;
        return a.Id.CompareTo(b.Id);
    };

    // PORT DEVIATION (GUO): ADR-0048. Offers are collected by the existing
    // AddLight path; only reach maps are evaluated here, never the full field.
    private static bool _displacementProfileApplied;
    private static string _lastLightMarkKey;

    /// <summary>
    /// PORT DEVIATION (GUO): displacement and parallax are persisted profile
    /// fields now; they used to be session-only statics set by the lab or a
    /// command-line flag. Apply them once, and let an explicit flag win.
    /// </summary>
    private static void ApplyDisplacementProfile()
    {
        if (_displacementProfileApplied) return;
        _displacementProfileApplied = true;
        Profile profile = ProfileManager.CurrentProfile;
        if (profile == null) return;
        // PORT DEVIATION (GUO): normal strength is a persisted setting now, not a
        // lab-only session value; an explicit -normalstrength still wins.
        if (!GUO.Renderer.DepthWorld.OrderedWorldDevice.NormalStrengthFromFlag)
            GUO.Renderer.DepthWorld.OrderedWorldDevice.NormalStrength =
                Math.Clamp(profile.SpeedModeNormalStrength,
                    GUO.Renderer.DepthWorld.OrderedWorldDevice.MinNormalStrength,
                    GUO.Renderer.DepthWorld.OrderedWorldDevice.MaxNormalStrength);
        if (GUO.Renderer.DepthWorld.OrderedWorldDevice.DisplacementScale <= 0f)
            GUO.Renderer.DepthWorld.OrderedWorldDevice.DisplacementScale = profile.SpeedModeDisplacement;
        if (GUO.Renderer.DepthWorld.OrderedWorldDevice.ParallaxDepth <= 0f)
            GUO.Renderer.DepthWorld.OrderedWorldDevice.ParallaxDepth = profile.SpeedModeParallax;
    }

    private void DrawSpeedLights(UltimaBatcher2D batcher,RenderTargets targets,ref Transform2D matrix)
    {
        // PORT DEVIATION (GUO): displacement and parallax used to be session
        // only, so a lighting-lab setting vanished on restart. Apply the stored
        // profile once, before the first speed frame; a command-line flag that
        // already set the static wins (it is not 0).
        ApplyDisplacementProfile();
        // PORT DEVIATION (GUO): one deterministic owner of LightOverride per
        // frame. In speed mode this path owns it and starts from nothing; in
        // any other mode it only drops the override it set last frame, so the
        // canvas realtime field (which runs first) keeps its texture.
        if(UseSpeedLights) targets.LightOverride=null;
        else if(ReferenceEquals(targets.LightOverride,_speedLightOverride)) targets.LightOverride=null;
        targets.SpeedLightBlend=null;
        GuoEffectPolicy.EnhancedShadowsProduced=false; // task 1136: set again only by a prepared frame
        if(!UseSpeedLights || !batcher.CanQueueSpeedLight) { if(!UseRealtimeLights) _rtSourceCount=0; return; }
        try
        {
            _rtField ??=new RealtimeLightField();
            long gridStart=System.Diagnostics.Stopwatch.GetTimestamp();
            bool gridChanged=BuildSpeedGrid();
            long reachStart=System.Diagnostics.Stopwatch.GetTimestamp();
            SpeedLightFrame.GridTicks+=reachStart-gridStart;
            _rtField.BeginSpeedReach(gridChanged);

            // PORT DEVIATION (GUO): a very subtle light that follows the
            // pointer. Re-added as the tile changes; each puff fades out, so
            // the world reacts to the cursor without a visible disc.
            // The cursor light is updated once per frame before both light
            // paths (UpdateRealtimeCursorLight), never here: a second call in
            // the same frame made the hover hysteresis count calls as frames.
            _rtSources ??=new RealtimeLightField.Source[RtSourceCapacity];
            // PORT DEVIATION (GUO): every light in the loaded chunks emits,
            // whether or not its static survived culling and got drawn. The
            // draw-time offers are deduped against this scan.
            CollectChunkLightSources();
            _rtSourceCount+=RealtimeLightEffects.Collect(Time.Ticks,_rtSources,_rtSourceCount,
                SpellLighting.Enabled(ProfileManager.CurrentProfile));
            // PORT DEVIATION (GUO): a stable source order. The draw-time offers
            // arrive in depth order, which changes when a mobile walks past, so
            // the same lamp held a different index each frame; every index-keyed
            // input downstream (structural lamp, shadow row, window key) could
            // then change with it. Sort by world identity instead: a still scene
            // keeps exactly the same order.
            new Span<RealtimeLightField.Source>(_rtSources,0,_rtSourceCount).Sort(RtSourceOrder);
            LightFrameTrace.Sources(new ReadOnlySpan<RealtimeLightField.Source>(_rtSources,0,_rtSourceCount));
            _speedLights ??=new SpeedLightFrame { ClearLightTarget=OnSpeedLightClear };
        // DEBUG-TEST: auto-open the diagnostics overlays for verification.
        if (!_lightStatsAutoOpened && System.Environment.GetEnvironmentVariable("GUO_LIGHTSTATS") == "1")
        {
            _lightStatsAutoOpened = true;
            UIManager.Add(new UI.Gumps.FpsGump(_world, 100, 100));
            UIManager.Add(new UI.Gumps.LightStatsGump(_world, 100, 260));
            GUO.Game.Scenes.StaticDrawStats.Enabled = true;
        }
            var frame=_speedLights;
            frame.Batcher=batcher;
            frame.LampShadowAtlas=frame.SunMask=default;
            frame.StructuralSunDepth=frame.StructuralSunParameters=default; frame.PhysicalWorld=null;
            frame.StructuralLampDepth=frame.StructuralLampParameters=default;
            frame.ReceiverSurface=default;
            frame.PhysicalShelter=null; frame.WeatherShelterEnabled=false;
            frame.SunShadowStrength=0;
#if DEBUG
            frame.AmbientProbeTerm=SpeedAmbientProbeTerm;
#endif
            frame.RenderInputs=null; frame.RenderPatches=null;
            frame.Count=Math.Min(_rtSourceCount,frame.Lights.Length);
            frame.Origin=batcher.SpeedSurfaceOrigin;
            GUO.Renderer.Lights.LightFrameTrace.Camera(matrix.X.X,_offset.X,_offset.Y);
            frame.Soften=Math.Clamp(ProfileManager.CurrentProfile.SpeedModeSoften,0,10);
            // PORT DEVIATION (GUO): lamp-shadow penumbra (percent of 0.3 tiles).
            frame.ShadowSoftnessTenths=3f*Math.Clamp(ProfileManager.CurrentProfile.SpeedModeShadowSoftness,0,300)*0.01f;
            // PORT DEVIATION (GUO): specular strength/gloss and floor relief.
            frame.Specular=Math.Clamp(ProfileManager.CurrentProfile.SpeedModeSpecular,0,200)*0.01f;
            frame.Gloss=Math.Clamp(ProfileManager.CurrentProfile.SpeedModeGloss,1,100);
            frame.FloorNormalRelief=Math.Clamp(ProfileManager.CurrentProfile.SpeedModeFloorNormalStrength,0,100)*0.01f;
            float level=RealtimeAmbientLevel();
            float floor=Math.Clamp(ProfileManager.CurrentProfile.SpeedModeNightFloor,0,100)*0.01f;
            var ambient=RealtimeLightField.AmbientFor(level);
            // PORT DEVIATION (GUO): the Sun / moon brightness control is a
            // manual override unless the simulated time of day is driving the
            // sun; it also supplies the warm/cool tint at dawn, dusk and night.
            float ambientMul=SunCycle.AmbientMultiplier(ProfileManager.CurrentProfile);
            Vector3 ambientTint=SunCycle.AmbientTint(ProfileManager.CurrentProfile);
            float ambientR=ambient.R*ambientMul*ambientTint.X;
            float ambientG=ambient.G*ambientMul*ambientTint.Y;
            float ambientB=ambient.B*ambientMul*ambientTint.Z;
            // PORT DEVIATION (GUO): Night Floor is a *minimum* ambient and is
            // applied after the sun multiplier. max(floor, level) was scaled by
            // a 0% Sun / moon slider, so at the owner's lamp-only night the
            // slider did nothing at all.
            if (floor > 0f)
            {
                Color floorAmbient=RealtimeLightField.AmbientFor(floor);
                ambientR=Math.Max(ambientR,floorAmbient.R);
                ambientG=Math.Max(ambientG,floorAmbient.G);
                ambientB=Math.Max(ambientB,floorAmbient.B);
            }

            frame.Ambient=new Vector3(ambientR,ambientG,ambientB);
            GUO.Renderer.Lights.LightFrameTrace.AmbientInputs("speed",floor,
                SunCycle.AmbientPercent(ProfileManager.CurrentProfile),ambientMul,level,
                new Color(ambientR,ambientG,ambientB));
            frame.RoofShare=RealtimeLightField.RoofDaylight+(1-RealtimeLightField.RoofDaylight)*(1-Math.Clamp(level,0,1));
            // PORT DEVIATION (GUO): light range/brightness controls (percent).
            float rangeMul=Math.Clamp(ProfileManager.CurrentProfile.SpeedModeLightRange,25,2000)*0.01f;
            float brightMul=Math.Clamp(ProfileManager.CurrentProfile.SpeedModeLightBrightness,25,200)*0.01f;
            // PORT DEVIATION (GUO): raw energy multiplier (candle base ~0.05).
            float energyBoost=Math.Clamp(ProfileManager.CurrentProfile.SpeedModeLightEnergy,25,1000)*0.01f;
            float zoomLen=matrix.X.Length();
            // PORT DEVIATION (GUO): two emitters per source, so the frame's
            // light cap now counts pairs. Keep whole pairs and drop the rest
            // rather than splitting one across the cap.
            int emitters=DualEmitter ? 2 : 1;
            int sources=Math.Min(frame.Count,frame.Lights.Length/emitters);
            int entries=sources*emitters;
            for(int s=0;s<sources;s++)
            {
                var source=_rtSources[s];
                // Scale radius/energy before the reach cache so the footprint,
                // falloff and pixel radius all agree. PORT DEVIATION (GUO): when
                // the range is widened, spread the same energy over the larger
                // footprint (energy / rangeMul) so the pool keeps a gradient
                // instead of saturating into a flat disc.
                // No spread compensation: Light brightness is literal, so 200%
                // really is twice the energy at any range.
                float energyMul=brightMul*energyBoost;
                // PORT DEVIATION (GUO): cap the shaded pool's screen size. At a
                // wide Light range each lamp's quad covered half the screen and
                // seven of them were most of the frame cost. The radius is
                // clamped before the reach map is built, so the falloff still
                // completes inside the quad (no hard edge).
                float capTiles=MaxLightPixelRadius/MathF.Max(0.001f,1.6f*22f*zoomLen);
                int radiusCapped=Math.Max(1,(int)MathF.Round(MathF.Min(source.Radius*rangeMul,capTiles)));
                source=new RealtimeLightField.Source(source.X,source.Y,source.Z,
                    radiusCapped,source.Color,source.OffsetX,source.OffsetY,
                    source.Curve,source.Energy*energyMul,source.CustomCurve);
                var centre=_rtField.LightOrigin(source.X,source.Y);
                for(int k=0;k<emitters;k++)
                {
                    int slot=s*emitters+k;
                    if(slot>=entries) break;
                    int z=source.Z+(DualEmitter && k==1 ? SecondaryLightZ : 0);
                    float share=DualEmitter ? (k==0 ? 1f-SecondaryLightShare : SecondaryLightShare) : 1f;
                    // The reach is per light: the raised twin sees over the low
                    // walls its partner is cut by, which is the point of the pair.
                    var emission=new RealtimeLightField.Source(source.X,source.Y,z,
                        source.Radius,source.Color,source.OffsetX,source.OffsetY,
                        source.Curve,source.Energy*share,source.CustomCurve);
                    var reach=_rtField.GetSpeedReach(in emission);
                    // The same wall standoff as ComputeReach, plus walking offsets.
                    emission=new RealtimeLightField.Source(emission.X,emission.Y,emission.Z,emission.Radius,
                        emission.Color,emission.OffsetX+centre.X-emission.X-0.5f,
                        emission.OffsetY+centre.Y-emission.Y-0.5f,
                        emission.Curve,emission.Energy,emission.CustomCurve);
                    float x=emission.X+emission.OffsetX+0.5f,y=emission.Y+emission.OffsetY+0.5f;
                    var pixel=matrix*new Vector2((x-y)*22-_offset.X,(x+y)*22-(emission.Z+10)*4-_offset.Y);
                    // PORT DEVIATION (GUO): ADR-0048's ±2.5%, ~1 Hz lamp flicker is
                    // disabled for now (owner request, 2026-11-30). The term is kept
                    // here so it can be restored by returning the sine expression.
                    float flicker = 1f;
                    // PORT DEVIATION (GUO): the shaded quad is a screen-space rect and
                    // anything outside it is simply not drawn. A receiver above the
                    // light (a roof, an upper wall) projects higher on screen than the
                    // lamp's own tile, so a tight quad sliced the pool with a hard
                    // horizontal line at its top edge. The shader already bounds the
                    // pool by the world radius, so the quad can be generous.
                    float quadRadius=GUO.Renderer.DepthWorld.OrderedWorldDevice.LightMaskMode>0
                        ? 20000f : 1.6f*emission.Radius*22*zoomLen*1.35f;
                    frame.Lights[slot]=new SpeedLightFrame.Entry { Source=emission,Reach=reach,PixelCentre=pixel,
                        PixelRadius=quadRadius,Flicker=flicker,ShadowRow=-1 };
                }
            }
            frame.Count=entries;
            // PORT DEVIATION (GUO): change-only light markers. Each line gives the
            // exact light the pass will draw and where it lands in viewport pixels,
            // so an on-screen box can be aimed at it instead of guessed.
            {
                var sb=new System.Text.StringBuilder();
                for(int i=0;i<entries;i++) { ref var e=ref frame.Lights[i];
                    sb.Append($" [{i}] id={e.Source.Id:X8} tile={e.Source.X},{e.Source.Y} z={e.Source.Z} r={e.Source.Radius} px={e.PixelCentre.X:0},{e.PixelCentre.Y:0} rad={e.PixelRadius:0}"); }
                string key=sb.ToString();
                if(key!=_lastLightMarkKey) { _lastLightMarkKey=key; GD.Print($"[lightmark] origin={frame.Origin.X},{frame.Origin.Y}{key}"); }
            }
            PrepareSpeedLightInputs(frame);
            using (var shadowTiming = new PerfStages.Scope(PerfStages.Stage.SpeedShadow))
                PrepareSpeedShadowInputs(frame,batcher,matrix);
            SpeedLightFrame.ReachTicks+=System.Diagnostics.Stopwatch.GetTimestamp()-reachStart;
            // PORT DEVIATION (GUO): a burst here (every lamp recomputed in one
            // frame) is the reach-cache wipe; 0-2 is the normal stale budget.
            GUO.Renderer.Lights.LightFrameTrace.Reach(_rtField.LastComputed,_rtField.SpeedCacheCount);
            using (var lightTiming = new PerfStages.Scope(PerfStages.Stage.SpeedLight))
                _speedLightOverride=batcher.QueueSpeedLight(frame);
            if(_speedLightOverride!=null) { targets.LightOverride=_speedLightOverride; targets.SpeedLightBlend=_darknessBlend; targets.SpeedLightAmbient=frame.Ambient; }
            // PORT DEVIATION (GUO): a still frame must keep one light target.
            // A new RID here means the presented light came from a different
            // pass/target; more than one such change in three frames is the
            // "lights flicker" signature, logged with the inputs that changed.
            if(RealtimeLightsDebug.SwapWatch && _speedLightOverride!=null)
                RealtimeLightsDebug.NoteTexture((long)_speedLightOverride.GetRid().Id,
                    sources:_rtField.LastComputed>0,geometry:false,origin:gridChanged);
        }
        catch(Exception error) { GD.PrintErr("[lighting-speed] classic lighting this frame: "+error.Message); }
        finally { _rtSourceCount=0; _rtKeys.Clear(); }
    }
}
