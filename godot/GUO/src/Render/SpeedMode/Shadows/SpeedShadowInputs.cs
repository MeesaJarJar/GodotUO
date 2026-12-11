// SPDX-License-Identifier: BSD-2-Clause
// GUO-owned, ADR-0048: game-thread snapshots, render-thread resource ownership.
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Godot;
using GUO.Renderer.Lights;
using GUO.Renderer.SpeedMode.WindowLight;
using GUO.Renderer.SpeedMode.PhysicalWorld;
using N2 = System.Numerics.Vector2;
using N3 = System.Numerics.Vector3;

namespace GUO.Renderer.SpeedMode.Shadows;

internal sealed class SpeedShadowInputs
{
    internal readonly Action<RenderingDevice,SpeedLightFrame> RenderCallback;
    internal readonly Action<RenderingDevice,Rid,Rid,Rid,Vector2I,Vector2I> PatchCallback;
    internal readonly Action ReleaseCallback;
    internal SpeedShadowInputs() { RenderCallback=Render; PatchCallback=RenderWindows; ReleaseCallback=Release; }
    internal readonly WallShadowGrid Grid = new();
    internal readonly ShadowLamp[] Lamps = new ShadowLamp[RealtimeLightEffects.FrameLightCap];
    internal readonly List<Stamp> Sun = new(1024);
    internal readonly List<WindowLightPatch> Windows = new(64);
    internal readonly List<WindowRayPatch> Rays=new(WindowRayPatch.Limit);
    // PORT DEVIATION (GUO): native sprite silhouettes for the 3D depth passes.
    internal readonly List<SpriteCaster> Casters=new(512);
    // PORT DEVIATION (GUO): additive 3D-marched scattering per lamp.
    internal readonly List<LampRayPassRd.Ray> LampRays=new(8);
    internal float LampRayStrength;
    private LampRayPassRd _lampRays;
    private WindowRayPassRd _rays;
    private WindowRayGate _rayGate;
    private Rid _rayMask;
    /// <summary>Fixture see-through: the ray occluder the last ticket published.</summary>
    internal bool RayMaskReady => _rayMask.IsValid;
    private int _generation;
    internal int LampCount, Requested;
    internal N3 Viewer;
    internal bool SunEnabled;
    // PORT DEVIATION (GUO): sun god-ray shape controls from the profile.
    internal float ShaftStrength=1f, ShaftLength=1f, ShaftDecay=1f;
    internal PhysicalWorldSnapshot PhysicalWorld;
    // Game-thread copy of the shared window-art atlas for the 3D depth passes.
    internal ReadOnlyMemory<byte> WallMask;
    internal ulong WallMaskVersion;
    internal PhysicalSunProjection PhysicalSun;
    internal StructuralSunDepthRd StructuralSun { get; private set; }
    internal PhysicalLampProjection PhysicalLamp;
    internal int StructuralLampOffer=-1;
    internal StructuralLampDepthRd StructuralLamp { get; private set; }
    internal bool ShelterEnabled;
    internal PhysicalShelterPassRd Shelter { get; private set; }
    private ProjectedShadowMaskRd _sun;
    private readonly StructuralLampDepthRd[] _lamp3d = new StructuralLampDepthRd[SpeedLightFrame.Max3dLamps];
    private readonly int[] _selected = new int[128];
    // PORT DEVIATION (GUO): per-lamp atlas budget. The nearest lamps refresh
    // every frame; each background lamp refreshes every ~background/8 frames.
    // This is what makes 100 shadow-casting lamps affordable.
    private const int LampAlwaysRefresh = 8, LampBackgroundRefresh = 8;
    private const int LampBackgroundFaceResolution = 192;
    private readonly ulong[] _lampIdentity = new ulong[SpeedLightFrame.Max3dLamps];
    private int _lampBackgroundCursor;
    private WindowLightPassRd _windows;

    internal readonly record struct Stamp(Texture2D Texture,Vector2 A,Vector2 B,Vector2 C,
        Vector2 U,Vector2 V,Vector2 W,float Opacity,float From,float To,float ReceiverZ=float.NaN);

    internal void Begin()
    {
        Sun.Clear(); Windows.Clear(); Rays.Clear(); Casters.Clear(); LampRays.Clear();
        PhysicalWorld=null;
        PhysicalSun=default; StructuralLampOffer=-1;
        _generation++; _rayGate.Clear(); _rayMask=default;
    }

    // Called only inside the core's admitted RD transaction. No scene access.
    internal void Render(RenderingDevice rd,SpeedLightFrame frame)
    {
        _rayGate.Clear(); _rayMask=default;
        frame.StructuralSunDepth=frame.StructuralSunParameters=default;
        frame.Lamp3dCount=0;
        for(int i=0;i<frame.Lamp3dDepth.Length;i++) frame.Lamp3dDepth[i]=frame.Lamp3dParameters[i]=default;
        frame.PhysicalWorld=PhysicalWorld;
        frame.PhysicalShelter=null;
        for(int i=0;i<frame.Count;i++) { frame.Lights[i].ShadowRow=-1;
            frame.Lights[i].LampDepth3d=frame.Lights[i].LampParams3d=default; }
        // PORT DEVIATION (GUO): 3D lamp shadows, one depth atlas per selected
        // light; no polar atlas and no polar sampling are used.
        if(Requested>0 && LampCount>0 && PhysicalWorld!=null)
        {
            int count=PolarShadowGeometry.Select(Lamps.AsSpan(0,LampCount),Viewer,Requested,_selected);
            for(int i=0;i<frame.Count;i++) frame.Lights[i].ShadowRow=-1;
            // PORT DEVIATION (GUO): 100 lamps, bounded per-frame work. The
            // nearest eight get a full-resolution atlas every frame (the held
            // and cursor lights live here); the rest rotate eight at a time at
            // 192 texels per face. Every selected light still owns a real 3D
            // atlas and casts a real shadow -- the far ones update on a short
            // round-robin delay instead of being dropped at an 8-lamp cap.
            int always=Math.Min(count,LampAlwaysRefresh);
            int background=count-always;
            int refresh=Math.Min(LampBackgroundRefresh,background);
            for(int s=0;s<count && s<SpeedLightFrame.Max3dLamps;s++)
            {
                int offer=_selected[s];
                ShadowLamp lamp=Lamps[offer];
                bool near=s<always;
                bool rotate=false;
                if(!near && background>0 && refresh>0)
                {
                    int slot=s-always;
                    rotate=((slot-_lampBackgroundCursor+background)%background)<refresh;
                }
                ulong identity=LampIdentity(in lamp);
                bool rendered=false;
                if(near || rotate)
                {
                    // A big lamp (the cursor light at range+) needs more shadow
                    // texels than 256 per face, or the flat floor shows depth
                    // quantisation bands. Background lamps are small on screen.
                    int faceRes=near?(lamp.Radius>=8f?512:256):LampBackgroundFaceResolution;
                    var projection=PhysicalLampProjection.Create(PhysicalWorld,lamp,new N2(frame.Origin.X,frame.Origin.Y),offer,faceRes);
                    _lamp3d[s]??=new StructuralLampDepthRd();
                    _lamp3d[s].Render(rd,PhysicalWorld,projection,WallMask.Span,WallMaskVersion,
                        CollectionsMarshal.AsSpan(Casters),false);
                    _lampIdentity[s]=identity;
                    rendered=true;
                }
                // A skipped slot may hold its previous lamp's atlas. Bind it
                // only while the lamp is unchanged; an unrendered new lamp waits
                // for its turn instead of wearing another light's shadow.
                if(_lamp3d[s]!=null && _lamp3d[s].DepthRid.IsValid
                    && (rendered || _lampIdentity[s]==identity))
                {
                    frame.Lights[offer].LampDepth3d=_lamp3d[s].DepthRid;
                    frame.Lights[offer].LampParams3d=_lamp3d[s].ParametersRid;
                    frame.Lights[offer].ShadowRow=s;
                    if(s+1>frame.Lamp3dCount) frame.Lamp3dCount=s+1;
                    if(LampRayStrength>0.001f && s<LampRayPassRd.MaxLamps) {
                        var rl=frame.Lights[offer];
                        LampRays.Add(new LampRayPassRd.Ray(rl.PixelCentre,Math.Max(1f,rl.PixelRadius),1f));
                    }
                }
            }
            if(background>0 && refresh>0) _lampBackgroundCursor=(_lampBackgroundCursor+refresh)%background;
            else _lampBackgroundCursor=0;
        }
        if(SunEnabled && Sun.Count>0) {
            _sun??=new ProjectedShadowMaskRd(rd,publish:false);
            _rayMask=Draw(_sun,Sun,frame.TargetSize,frame.ReceiverSurface);
            frame.SunMask=_rayMask;
        }
        if(SunEnabled && PhysicalWorld!=null && PhysicalSun.Strength>0) {
            StructuralSun??=new StructuralSunDepthRd();
            StructuralSun.Render(rd,PhysicalWorld,PhysicalSun,WallMask.Span,WallMaskVersion,
                CollectionsMarshal.AsSpan(Casters));
            frame.StructuralSunDepth=StructuralSun.DepthRid;
            frame.StructuralSunParameters=StructuralSun.ParametersRid;
        }
        else { StructuralSun?.Dispose(); StructuralSun=null; }

        if(ShelterEnabled && PhysicalWorld!=null) {
            Shelter??=new PhysicalShelterPassRd();
            Shelter.Render(rd,PhysicalWorld,frame.ReceiverSurface,frame.Origin,frame.TargetSize);
            if(Shelter.Ready) frame.PhysicalShelter=Shelter.Texture;
        }
        else { Shelter?.Dispose(); Shelter=null; }
        bool rayReady=SunEnabled && Rays.Count>0 && _rayMask.IsValid;
        _rayGate.Prepare(_generation,rayReady,frame.Origin,frame.TargetSize);
        if(!rayReady) { _rays?.Dispose(); _rays=null; }
    }

    // A slot's atlas belongs to one lamp. Identity is the lamp's 3D position
    // and radius: stable for a static sconce, changing for the cursor or a
    // carried light, so a skipped slot never binds another light's shadow.
    private static ulong LampIdentity(in ShadowLamp lamp)
    {
        ulong h=(ulong)BitConverter.SingleToUInt32Bits(lamp.Position.X);
        h=(h^(ulong)BitConverter.SingleToUInt32Bits(lamp.Position.Y))*1099511628211UL;
        h=(h^(ulong)BitConverter.SingleToUInt32Bits(lamp.Position.Z))*1099511628211UL;
        h=(h^(ulong)BitConverter.SingleToUInt32Bits(lamp.Radius))*1099511628211UL;
        return h==0UL ? 1UL : h;
    }

    private static Rid Draw(ProjectedShadowMaskRd mask,List<Stamp> stamps,Vector2I size,Rid receiverSurface)
    {
        mask.Begin(size.X,size.Y,receiverSurface);
        foreach(var s in stamps) mask.Stamp(s.Texture,s.A,s.B,s.C,s.U,s.V,s.W,s.Opacity,s.From,s.To,s.ReceiverZ);
        return mask.Finish()!=null && !mask.Failed ? mask.ShadowRid : default;
    }

    private static string _lastWindowRayKey = string.Empty;

    internal void RenderWindows(RenderingDevice rd,Rid framebuffer,Rid surface,Rid lightTexture,Vector2I origin,Vector2I size)
    {
        // PORT DEVIATION (GUO): why god rays are (not) drawn, once per change.
        {
            string key = $"{Rays.Count}|{Windows.Count}|{ShaftStrength:0.00}|{ShaftLength:0.00}|{ShaftDecay:0.00}|{_rays?.Failure != null}";
            if (key != _lastWindowRayKey)
            {
                _lastWindowRayKey = key;
                GUO.Utility.Logging.Log.Info(
                    $"[windowrays] rays={Rays.Count} windows={Windows.Count} " +
                    $"strength={ShaftStrength:0.00} length={ShaftLength:0.00} decay={ShaftDecay:0.00}");
            }
        }
        if(_rayGate.Consume(_generation,origin,size)) {
            _rays??=new WindowRayPassRd();
            if(!_rays.Draw(rd,framebuffer,surface,_rayMask,new N2(origin.X,origin.Y),size.X,size.Y,
                    CollectionsMarshal.AsSpan(Rays),ShaftStrength,ShaftLength,ShaftDecay))
                // Core discards the entire light transaction and restores classic
                // lighting; a partial optional draw must never be published.
                throw new InvalidOperationException("Window receiver shafts failed: "+_rays.Failure);
        }
        _rayMask=default;
        if(LampRays.Count>0) {
            _lampRays??=new LampRayPassRd();
            _lampRays.Draw(rd,framebuffer,lightTexture,size,CollectionsMarshal.AsSpan(LampRays),LampRayStrength);
        }
        if(Windows.Count==0) return;
        _windows??=new WindowLightPassRd();
        _windows.Draw(rd,framebuffer,surface,new N2(origin.X,origin.Y),size.X,size.Y,CollectionsMarshal.AsSpan(Windows));
    }

    // Core invokes this before dropping the light target on off, failure,
    // resize or shutdown. Objects may be recreated on a later valid ticket.
    internal void Release()
    {
        _sun?.DisposeAll(); _sun=null;
        StructuralSun?.Dispose(); StructuralSun=null;
        foreach(var l in _lamp3d) l?.Dispose();
        Shelter?.Dispose(); Shelter=null;
        _windows?.Dispose(); _windows=null;
        _rays?.Dispose(); _rays=null; _rayGate.Clear(); _rayMask=default;
        _lampRays?.Dispose(); _lampRays=null; LampRays.Clear();
    }

    internal static Stamp Project(Texture2D texture,GUO.Compat.Rectangle uv,Vector2 position,
        Vector2 anchor,Vector2 projection,float opacity,bool flip,Transform2D view)
    {
        float height=Math.Max(1,anchor.Y-position.Y);
        Vector2 across=new Vector2(projection.Y,-projection.X).Normalized();
        Vector2 Point(float x,float y)=>view*(anchor+across*(x-anchor.X)+projection*y);
        float from=(anchor.Y-position.Y)/height,to=(anchor.Y-position.Y-uv.Height)/height;
        float tw=texture.GetWidth(),th=texture.GetHeight();
        float u0=(uv.X+.5f)/tw,u1=(uv.Right-.5f)/tw;
        if(flip) (u0,u1)=(u1,u0);
        return new Stamp(texture,Point(position.X,from),Point(position.X+uv.Width,from),Point(position.X,to),
            new Vector2(u0,(uv.Y+.5f)/th),new Vector2(u1,(uv.Y+.5f)/th),new Vector2(u0,(uv.Bottom-.5f)/th),opacity,from,to);
    }
}
