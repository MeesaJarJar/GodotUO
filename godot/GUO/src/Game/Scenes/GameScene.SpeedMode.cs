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
    private ulong _cursorLightMs;
    // PORT DEVIATION (GUO): largest shaded light quad, in screen pixels.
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
    // Other slice adapters implement these in their own GameScene partial.
    partial void PrepareSpeedLightInputs(SpeedLightFrame frame);
    partial void PrepareSpeedShadowInputs(SpeedLightFrame frame,UltimaBatcher2D batcher,Transform2D matrix);
    partial void DisposeSpeedShadows();
    partial void BindSpeedLightTarget(UltimaBatcher2D batcher,Texture2D lightTarget,Vector4 targetPixelBounds,Vector3 ambient);
    partial void ClearSpeedLightTarget(UltimaBatcher2D batcher);
    private void OnSpeedLightTarget(UltimaBatcher2D batcher,Texture2D lightTarget,Vector4 bounds,Vector3 ambient)
        =>BindSpeedLightTarget(batcher,lightTarget,bounds,ambient);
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

    // PORT DEVIATION (GUO): ADR-0048. Offers are collected by the existing
    // AddLight path; only reach maps are evaluated here, never the full field.
    private void DrawSpeedLights(UltimaBatcher2D batcher,RenderTargets targets,ref Transform2D matrix)
    {
        if(ReferenceEquals(targets.LightOverride,_speedLightOverride)) targets.LightOverride=null;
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
            if (ProfileManager.CurrentProfile.CursorLight)
            {
                // PORT DEVIATION (GUO): invert the exact projection the light
                // shader uses: pixel = matrix * ((x-y)*22 - offset.X,
                // (x+y)*22 - (z+10)*4 - offset.Y). MouseToWorldPosition already
                // undoes the camera matrix, so what is left is the draw offset
                // and the Z term. Deriving the tile from the player's position
                // instead put the pool a fixed distance from the cursor.
                var self = _world.Player;
                if (self == null) { RealtimeLightEffects.ClearCursor(); return; }
                int tx = self.X, ty = self.Y;
                if (SelectedObject.Object is GUO.Game.GameObjects.GameObject hovered)
                {
                    tx = hovered.X;
                    ty = hovered.Y;
                }
                // Guard against a stale pick: the pool must stay near the player.
                if (Math.Abs(tx - self.X) > 40 || Math.Abs(ty - self.Y) > 40)
                {
                    tx = self.X;
                    ty = self.Y;
                }

                RealtimeLightEffects.SetCursor(tx, ty, 0, 3,
                    new Color(1f, 0.94f, 0.82f), LightCurve.E, 0.9f);
            }
            else
            {
                RealtimeLightEffects.ClearCursor();
            }

            _rtSources ??=new RealtimeLightField.Source[RtSourceCapacity];
            // PORT DEVIATION (GUO): every light in the loaded chunks emits,
            // whether or not its static survived culling and got drawn. The
            // draw-time offers are deduped against this scan.
            CollectChunkLightSources();
            _rtSourceCount+=RealtimeLightEffects.Collect(Time.Ticks,_rtSources,_rtSourceCount,
                SpellLighting.Enabled(ProfileManager.CurrentProfile));
            _speedLights ??=new SpeedLightFrame { BindLightTarget=OnSpeedLightTarget,ClearLightTarget=OnSpeedLightClear };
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
            frame.Soften=Math.Clamp(ProfileManager.CurrentProfile.SpeedModeSoften,0,10);
            // PORT DEVIATION (GUO): lamp-shadow penumbra (percent of 0.3 tiles).
            frame.ShadowSoftnessTenths=3f*Math.Clamp(ProfileManager.CurrentProfile.SpeedModeShadowSoftness,0,300)*0.01f;
            // PORT DEVIATION (GUO): specular strength/gloss and floor relief.
            frame.Specular=Math.Clamp(ProfileManager.CurrentProfile.SpeedModeSpecular,0,200)*0.01f;
            frame.Gloss=Math.Clamp(ProfileManager.CurrentProfile.SpeedModeGloss,1,100);
            frame.FloorNormalRelief=Math.Clamp(ProfileManager.CurrentProfile.SpeedModeFloorNormalStrength,0,100)*0.01f;
            float level=RealtimeAmbientLevel();
            float floor=Math.Clamp(ProfileManager.CurrentProfile.SpeedModeNightFloor,0,100)*0.01f;
            var ambient=RealtimeLightField.AmbientFor(Math.Max(floor,level));
            // PORT DEVIATION (GUO): sun/moon brightness control (percent).
            float ambientMul=Math.Clamp(ProfileManager.CurrentProfile.SpeedModeAmbientBrightness,0,200)*0.01f;
            frame.Ambient=new Vector3(ambient.R*ambientMul,ambient.G*ambientMul,ambient.B*ambientMul);
            frame.RoofShare=RealtimeLightField.RoofDaylight+(1-RealtimeLightField.RoofDaylight)*(1-Math.Clamp(level,0,1));
            // PORT DEVIATION (GUO): light range/brightness controls (percent).
            float rangeMul=Math.Clamp(ProfileManager.CurrentProfile.SpeedModeLightRange,25,2000)*0.01f;
            float brightMul=Math.Clamp(ProfileManager.CurrentProfile.SpeedModeLightBrightness,25,200)*0.01f;
            // PORT DEVIATION (GUO): raw energy multiplier (candle base ~0.05).
            float energyBoost=Math.Clamp(ProfileManager.CurrentProfile.SpeedModeLightEnergy,25,1000)*0.01f;
            for(int i=0;i<frame.Count;i++)
            {
                var source=_rtSources[i];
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
                float zoomLen=matrix.X.Length();
                float capTiles=MaxLightPixelRadius/MathF.Max(0.001f,1.6f*22f*zoomLen);
                int radiusCapped=Math.Max(1,(int)MathF.Round(MathF.Min(source.Radius*rangeMul,capTiles)));
                source=new RealtimeLightField.Source(source.X,source.Y,source.Z,
                    radiusCapped,source.Color,source.OffsetX,source.OffsetY,
                    source.Curve,source.Energy*energyMul,source.CustomCurve);
                var reach=_rtField.GetSpeedReach(in source);
                var centre=_rtField.LightOrigin(source.X,source.Y);
                // The same wall standoff as ComputeReach, plus walking offsets.
                source=new RealtimeLightField.Source(source.X,source.Y,source.Z,source.Radius,source.Color,
                    source.OffsetX+centre.X-source.X-0.5f,source.OffsetY+centre.Y-source.Y-0.5f,
                    source.Curve,source.Energy,source.CustomCurve);
                float x=source.X+source.OffsetX+0.5f,y=source.Y+source.OffsetY+0.5f;
                var pixel=matrix*new Vector2((x-y)*22-_offset.X,(x+y)*22-(source.Z+10)*4-_offset.Y);
                float flicker=0.975f+0.025f*MathF.Sin(Time.Ticks*0.006f+source.X*7.13f+source.Y*3.17f);
                // PORT DEVIATION (GUO): the shaded quad is a screen-space rect and
                // anything outside it is simply not drawn. A receiver above the
                // light (a roof, an upper wall) projects higher on screen than the
                // lamp's own tile, so a tight quad sliced the pool with a hard
                // horizontal line at its top edge. The shader already bounds the
                // pool by the world radius, so the quad can be generous.
                frame.Lights[i]=new SpeedLightFrame.Entry { Source=source,Reach=reach,PixelCentre=pixel,
                    PixelRadius=1.6f*source.Radius*22*zoomLen*1.35f,Flicker=flicker,ShadowRow=-1 };
            }
            PrepareSpeedLightInputs(frame);
            using (var shadowTiming = new PerfStages.Scope(PerfStages.Stage.SpeedShadow))
                PrepareSpeedShadowInputs(frame,batcher,matrix);
            SpeedLightFrame.ReachTicks+=System.Diagnostics.Stopwatch.GetTimestamp()-reachStart;
            using (var lightTiming = new PerfStages.Scope(PerfStages.Stage.SpeedLight))
                _speedLightOverride=batcher.QueueSpeedLight(frame);
            if(_speedLightOverride!=null) { targets.LightOverride=_speedLightOverride; targets.SpeedLightBlend=_darknessBlend; targets.SpeedLightAmbient=frame.Ambient; }
        }
        catch(Exception error) { GD.PrintErr("[lighting-speed] classic lighting this frame: "+error.Message); }
        finally { _rtSourceCount=0; _rtKeys.Clear(); }
    }
}
