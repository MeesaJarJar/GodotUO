// SPDX-License-Identifier: BSD-2-Clause
// PORT DEVIATION (GUO): ADR-0048 opt-in scene adapter. Native draw/pick lists unchanged.
using System;
using System.Collections.Generic;
using Godot;
using GUO.Assets;
using GUO.Configuration;
using GUO.Game.GameObjects;
using GUO.Renderer;
using GUO.Renderer.Lights;
using GUO.Renderer.SpeedMode;
using GUO.Renderer.SpeedMode.Shadows;
using GUO.Renderer.SpeedMode.WindowLight;
using GUO.Renderer.SpeedMode.PhysicalWorld;
using N2=System.Numerics.Vector2;
using N3=System.Numerics.Vector3;
using N4=System.Numerics.Vector4;

namespace GUO.Game.Scenes;

internal partial class GameScene
{
    private SpeedShadowInputs _speedShadows;
    private sealed class SpeedWindowCandidates { internal int Version=-1; internal readonly List<GameObject> Objects=new(); }
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<GUO.Game.Map.Chunk,SpeedWindowCandidates> _speedWindowCandidates=new();
    private ulong _shadowGridHash;
    private ulong _shadowGridContentHash;
    // PORT DEVIATION (GUO): perf. Per-frame split of the SpeedShadow stage,
    // read by the -lightstats overlay: grid rebuild, physical/sun/window
    // capture before the walk, the walk itself, and the caster projections.
    internal static double SpeedShadowGridMs, SpeedShadowPhysicalMs, SpeedShadowScanMs, SpeedShadowCastMs;
    internal static long SpeedShadowWindowHits, SpeedShadowWindowMisses;
    // PORT DEVIATION (GUO): upstream's window-candidate verifier (GUO_SPEED_WINDOW_VERIFY)
    // is not carried in this branch's rewritten window cache, but the -perf probe
    // still reports its counters. They stay zero unless the verifier is ported.
    internal static readonly bool SpeedWindowVerify=System.Environment.GetEnvironmentVariable("GUO_SPEED_WINDOW_VERIFY")=="1";
    internal static long SpeedWindowVerifyFrames,SpeedWindowVerifyMismatches,SpeedWindowVerifyObjects;

    private static string _lastShaftGates = string.Empty;
    private static string _lastPhysicalKey = string.Empty;

    /// <summary>Why the window/god-ray walk is (not) running, once per change.</summary>
    private static void LogShaftGates(bool windows, bool sunShadows, float strength)
    {
        string signature = $"{windows}|{sunShadows}|{strength:0.00}";
        if (signature == _lastShaftGates) return;
        _lastShaftGates = signature;
        GUO.Utility.Logging.Log.Info(
            $"[shafts] window_light={windows} sun_shadows={sunShadows} sun_strength={strength:0.00} " +
            $"walk={(windows ? "on" : "off")} (needs window light, a window in view and a lit sun)");
    }
    // PORT DEVIATION (GUO): last frame's polar/structural lamp selection, so
    // the selection can be sticky instead of regrouping from scratch each
    // frame. Positions are stored, not indices: the source list is re-sorted
    // each frame and the pointer light can move a tile, shifting every index.
    private readonly int[] _polarSelected = new int[10];
    private int _polarSelectedCount;
    private readonly System.Numerics.Vector3[] _polarPrevious = new System.Numerics.Vector3[10];
    private int _polarPreviousCount;
    // PORT DEVIATION (GUO): perf. The window/god-ray gather walks every object
    // of every visible chunk for a handful of openings. Its whole input is
    // watermarked by SpeedWindowKey; on a match the patches computed for the
    // previous frame are put back on the fresh inputs instead of walking.
    // WindowLightPatch/WindowRayPatch are plain structs: no texture, GPU
    // resource, size or render target is retained here.
    private readonly List<WindowLightPatch> _speedWindowCache = new(64);
    private readonly List<WindowRayPatch> _speedRayCache = new(WindowRayPatch.Limit);
    private readonly List<SpeedWindowSource> _speedWindowSources = new(64);
    private ulong _speedWindowKey;
    private bool _speedWindowKeyValid;
    // One object the walk found with a window-opening graphic, whether it
    // yielded a patch, and where its patches and rays sit in the cache.
    private readonly record struct SpeedWindowSource(GameObject Obj, ushort Graphic, int X, int Y, int Z,
        bool Allowed, int Patch, int Patches, int Ray, int Rays);

    // PORT DEVIATION (GUO, adapted from UOHD2D): the depth atlas is captured from
    // the light's real emitter height, the same +10 the shading pass uses. The
    // old extra +12 put a held light's shadow camera above an interior storey
    // (floor +10 +12 = +22, while the next floor is about +20), so the ceiling
    // was the first thing the atlas saw and every room receiver tested behind
    // it -- indoors went black while the same light worked outdoors.
    private const int ShadowLiftZ = 0;
    private static long _physicalWorldIdentityCounter;
    private readonly ulong _physicalWorldIdentity=(ulong)System.Threading.Interlocked.Increment(ref _physicalWorldIdentityCounter);
    private ulong _physicalGeneration;
    internal int SpeedWindowCount=>_speedShadows?.Windows.Count??0;
    internal int SpeedSunStampCount=>_speedShadows?.Sun.Count??0;
    internal string SpeedSunSource { get; private set; }
    private static string _lastSunLogKey;

    // Called after the core has retired its previous ticket and built reaches.
    // The existing profile and validated world clock are read at this seam.
    partial void PrepareSpeedShadowInputs(SpeedLightFrame frame,UltimaBatcher2D batcher,Transform2D matrix)
    {
        var profile=ProfileManager.CurrentProfile;
        int lamps=profile.SpeedModeLampShadows;
        bool sun=profile.SpeedModeSunShadows,windows=profile.SpeedModeWindowLight;
        bool shafts=profile.AtmoShaftsEnabled;
        _speedShadows??=new SpeedShadowInputs();
        var inputs=_speedShadows; inputs.Begin();
        // PORT DEVIATION (GUO): window light and god rays are separate now.
        // Rays need window openings in the world data, but not the window
        // illumination toggle; a window patch is only added when that is on.
        if(!windows) inputs.Windows.Clear();
        inputs.LampCount=frame.Count; inputs.Requested=Math.Clamp(lamps,0,100); inputs.SunEnabled=sun;
        // PORT DEVIATION (GUO): sun god-ray shape controls (percent -> scale).
        inputs.ShaftStrength=Math.Clamp(profile.AtmoShaftStrength,0,200)*0.01f;
        inputs.ShaftLength=Math.Clamp(profile.AtmoShaftLength,25,400)*0.01f;
        inputs.ShaftDecay=Math.Clamp(profile.AtmoShaftDecay,0,200)*0.01f;
        // PORT DEVIATION (GUO): per-lamp scattering slider (Options: Light rays %).
        inputs.LampRayStrength=Math.Clamp(profile.LightShafts,0,100)*0.01f;
        inputs.ShelterEnabled=frame.WeatherShelterEnabled=profile.SpeedModeWeather;
        inputs.Viewer=new N3(_world.Player.X,_world.Player.Y,_world.Player.Z);
        for(int i=0;i<frame.Count;i++) {
            var s=frame.Lights[i].Source;
            // PORT DEVIATION (GUO): the depth atlas is captured from the flame
            // itself (Z+10, the same point the shading pass uses). The old extra
            // lift put a held light's camera above the room's next floor, so the
            // ceiling was the first surface in the atlas and the room went black.
            inputs.Lamps[i]=new ShadowLamp(new N3(s.X+s.OffsetX+.5f,s.Y+s.OffsetY+.5f,s.Z+10+ShadowLiftZ),s.Radius,(uint)i);
        }
        ref var tiles=ref Client.Game.UO.FileManager.TileData.StaticData;
        long stageAt=System.Diagnostics.Stopwatch.GetTimestamp();
        // The reach snapshot already has stable chunk membership/content stamps.
        // Rebuild from source, never aggregate BlockTop (which includes trees).
        // Both halves of the grid hash compare: either changing means new source.
        if(_shadowGridHash!=_speedGridLayout || _shadowGridContentHash!=_speedGridContent || inputs.Grid.Width==0) {
            inputs.Grid.Begin(_rtField.OriginX,_rtField.OriginY,_rtField.Width,_rtField.Height);
            foreach(var chunk in _speedGridChunks) for(int y=0;y<8;y++) for(int x=0;x<8;x++) {
                bool foliage=false;
                for(var o=chunk.Tiles[x,y];o!=null;o=o.TNext)
                    if(o is Static or Multi && o.Graphic<tiles.Length && tiles[o.Graphic].IsFoliage) foliage=true;
                for(var o=chunk.Tiles[x,y];o!=null;o=o.TNext) {
                    if(o is not (Static or Multi) || o.Graphic>=tiles.Length) continue;
                    ref var data=ref tiles[o.Graphic];
                    // An arrow slit is flagged Window but casts like solid masonry (LightOpenings).
                    var flags=LightOpenings.TransmissionFlags(o.Graphic,data.Flags);
                    if(!WallShadowGrid.Accepts(flags,data.Height,data.Name,foliage)) continue;
                    WallFaces faces=data.IsWall ? WallFaces.For(o.Graphic) : default;
                    if(faces.Count==0) inputs.Grid.AddBlocker(o.X,o.Y,o.Z+data.Height,flags,data.Height,data.Name,foliage);
                    else {
                        // PORT DEVIATION (GUO): the art aperture belongs to the
                        // physical snapshot now; the grid keeps plain wall planes.
                        inputs.Grid.AddEdge(o.X,o.Y,faces.First.AlongX,faces.First.Offset,o.Z+data.Height);
                        if(faces.Count>1) inputs.Grid.AddEdge(o.X,o.Y,faces.Second.AlongX,faces.Second.Offset,o.Z+data.Height);
                    }
                }
            }
            _shadowGridHash=_speedGridLayout;
            _shadowGridContentHash=_speedGridContent;
        }
        long gridAt=System.Diagnostics.Stopwatch.GetTimestamp();
        SpeedShadowGridMs=(gridAt-stageAt)*1000.0/System.Diagnostics.Stopwatch.Frequency;
        // Validated packet0x5B wins; otherwise use the named brightness
        // approximation. Never derive server time from the PC clock.
#if GUO_LABS
        var sky=GUO.Labs.LightingClock.LightingTestClock.Resolve(profile,_world.ShardClock,RealtimeAmbientLevel(),Time.Ticks);
#else
        var sky=SunShadowProjection.Resolve(_world.ShardClock,RealtimeAmbientLevel(),Time.Ticks);
#endif
        // PORT DEVIATION (GUO): one simulated time of day drives the sun. The
        // manual pinned angle and the Sun / moon brightness slider are ignored
        // while auto is on; turning it off restores the old controls.
        bool timeOfDay = profile.SpeedModeTimeOfDayAuto;
        var cycle = SunCycle.At(profile.SpeedModeTimeOfDay);
        if (timeOfDay)
        {
            sky = (cycle.Direction, cycle.Length, cycle.Strength, "time-of-day");
        }
        else if (profile.SunAngleOverride)
        {
            var pinned = SunShadowProjection.FromAngles(profile.SunAzimuth, profile.SunAltitude);
            sky = (pinned.Direction, pinned.Length, pinned.Strength, "profile-angle");
        }
        frame.ViewerTile=new Vector2(_world.Player.X,_world.Player.Y);
        SpeedSunSource=sky.Source;
        // PORT DEVIATION (GUO): the shaft march runs in tile space. `Direction`
        // is the 2D shadow offset (the horizontal travel of the light), so the
        // azimuth comes from it and the vertical from the cycle's elevation.
        {
            var d = sky.Direction;
            float horizontal = MathF.Sqrt(d.X * d.X + d.Y * d.Y);
            float elevation = Math.Clamp(cycle.ElevationDeg, 1f, 89f) * MathF.PI / 180f;
            frame.SunDirection3 = horizontal > 1e-4f
                ? new Vector3(-d.X / horizontal * MathF.Cos(elevation),
                              -d.Y / horizontal * MathF.Cos(elevation),
                              MathF.Sin(elevation))
                : new Vector3(0f, 0f, 1f);
            frame.SunColour = timeOfDay ? cycle.Tint : Vector3.One;
        }
        float appliedBrightness = timeOfDay
            ? cycle.Brightness
            : SunCycle.AmbientPercent(profile) * 0.01f;
        Vector3 appliedTint = timeOfDay ? cycle.Tint : Vector3.One;
        string sunKey = $"{timeOfDay}|{cycle.Time:0.00}|{appliedBrightness:0.00}|" +
            $"{sky.Source}|{sky.Direction.X:0.000}|{sky.Direction.Y:0.000}|" +
            $"{sky.Length:0.00}|{sky.Strength:0.00}";
        if (sunKey != _lastSunLogKey)
        {
            _lastSunLogKey = sunKey;
            GD.Print($"[sun] time={cycle.Time:0.00} elev={cycle.ElevationDeg:0.0} deg " +
                $"azim={cycle.AzimuthDeg:0.0} deg brightness={appliedBrightness:0.00} " +
                $"strength={sky.Strength:0.00} length={sky.Length:0.00} " +
                $"tint=({appliedTint.X:0.00},{appliedTint.Y:0.00},{appliedTint.Z:0.00}) " +
                $"body={cycle.Body} source={sky.Source}");
        }
        frame.SunShadowStrength=sun ? sky.Strength : 0;
#if GUO_LABS
        frame.LightingStudy=new Vector4(-sky.Direction.X,-sky.Direction.Y,
            RealtimeAmbientLevel(),GUO.Labs.LightingStudy.LightingStudy.Enabled ? 1 : 0);
#endif
        if(sun && sky.Strength>0 || inputs.Requested>0 && frame.Count>0 || inputs.ShelterEnabled) {
            // Physical source is independent of visible chunks and roof cutaways.
            // Keep a bounded, chunk-aligned region around the current viewer.
            int x=(_world.Player.X>>3)*8-24,y=(_world.Player.Y>>3)*8-24;
            inputs.PhysicalWorld=CaptureSpeedPhysicalWorld(_physicalWorldIdentity,++_physicalGeneration,
                new PhysicalRect(x,y,PhysicalWorldBuilder.MaxSide,PhysicalWorldBuilder.MaxSide));
            if(sun && sky.Strength>0) inputs.PhysicalSun=PhysicalSunProjection.Create(inputs.PhysicalWorld,
                new N2(frame.Origin.X,frame.Origin.Y),sky.Direction,sky.Length,sky.Strength);
        }
        // The snapshot's window/door faces own an art cell, so publish the atlas
        // after the capture: every cell this frame's triangles reference exists.
        inputs.WallMask=GUO.Renderer.SpeedMode.PhysicalWorld.ArtMaskAtlas.Published;
        inputs.WallMaskVersion=GUO.Renderer.SpeedMode.PhysicalWorld.ArtMaskAtlas.Version;
        // PORT DEVIATION (GUO): the structural sun (and therefore every sun
        // shadow and shaft) needs a physical world snapshot. Say whether one was
        // produced, once per change, instead of leaving it to guesswork.
        {
            string physicalKey = $"{inputs.PhysicalWorld != null}|{inputs.PhysicalSun != null}|{inputs.Sun.Count}";
            if (physicalKey != _lastPhysicalKey)
            {
                _lastPhysicalKey = physicalKey;
                GUO.Utility.Logging.Log.Info(
                    $"[physical] world={(inputs.PhysicalWorld != null ? "yes" : "no")} " +
                    $"sun={(inputs.PhysicalSun != null ? "yes" : "no")} casters={inputs.Sun.Count} " +
                    $"speed_active={GUO.Renderer.SpeedMode.SpeedModeDebug.Active} " +
                    $"supported={GUO.Renderer.SpeedMode.SpeedModeDebug.Supported}");
            }
        }
        N2 ray=sky.Direction;
        Vector2 direction=new(ray.X-ray.Y,ray.X+ray.Y);
        direction=direction.Normalized();
        Transform2D view=matrix;
        // PORT DEVIATION (GUO): characters are shadow observers too, so a lamp
        // beside a visible mobile is admitted even when it is not near the
        // player. Without this a character only shadowed under the player's
        // own lamps.
        Span<N3> observers=stackalloc N3[32];
        int observerCount=0;
        foreach(var mobile in _world.Mobiles.Values) {
            if(mobile==null || mobile.IsDestroyed || !mobile.AllowedToDraw || mobile.Z>=_maxZ) continue;
            if(observerCount>=observers.Length) break;
            observers[observerCount++]=new N3(mobile.X,mobile.Y,mobile.Z);
        }
        // PORT DEVIATION (GUO): the polar/structural selection is sticky (see
        // Select's previous argument), matched by lamp position. In a field of
        // similar lamps, or with a mobile walking between them, the two nearest
        // swap places every frame without it; the swapped-out lamp loses its
        // polar reach and its structural certification, which reads as that
        // lamp flickering.
        int selectedCount=PolarShadowGeometry.Select(inputs.Lamps.AsSpan(0,frame.Count),inputs.Viewer,inputs.Requested,_polarSelected,
            observers[..observerCount],_polarPrevious.AsSpan(0,_polarPreviousCount));
        for(int i=0;i<selectedCount;i++) _polarPrevious[i]=inputs.Lamps[_polarSelected[i]].Position;
        _polarSelectedCount=selectedCount;
        _polarPreviousCount=selectedCount;
        if(selectedCount>0 && inputs.PhysicalWorld!=null) {
            inputs.StructuralLampOffer=_polarSelected[0];
            inputs.PhysicalLamp=PhysicalLampProjection.Create(inputs.PhysicalWorld,inputs.Lamps[_polarSelected[0]],
                new N2(frame.Origin.X,frame.Origin.Y),_polarSelected[0]);
        }
        // PORT DEVIATION (GUO): name the shadow selection. A still scene must
        // keep the same structural lamp and the same polar count; a change here
        // flips a lamp between certified-visible and reach-shadowed light.
        GUO.Renderer.Lights.LightFrameTrace.Shadows(inputs.StructuralLampOffer,selectedCount);
        long physicalAt=System.Diagnostics.Stopwatch.GetTimestamp();
        SpeedShadowPhysicalMs=(physicalAt-gridAt)*1000.0/System.Diagnostics.Stopwatch.Frequency;
        // PORT DEVIATION (GUO): perf. With both window light and god rays off
        // the walk below adds nothing (CollectSpeedWindow is its only effect),
        // as upstream's own `windows || shafts` guard already implies.
        // PORT DEVIATION (GUO): why the window/god-ray walk is (not) running, so
        // "no god rays" is answerable from the log instead of guessed at.
        LogShaftGates(windows, sun, sky.Strength);
        if(windows || shafts) {
            if(CanReuseSpeedWindows(frame,ray,sky.Length,sky.Strength,RealtimeAmbientLevel(),view,windows,shafts,sun))
            {
                SpeedShadowWindowHits++;
                ReplaySpeedWindows(inputs);
            }
            else {
                SpeedShadowWindowMisses++;
                _speedWindowKeyValid=false;
                _speedWindowCache.Clear(); _speedRayCache.Clear(); _speedWindowSources.Clear();
                foreach(var chunk in _visibleChunks) {
                    if(chunk==null || chunk.IsDestroyed) continue;
                    for(int y=0;y<8;y++) for(int x=0;x<8;x++) for(var obj=chunk.Tiles[x,y];obj!=null;obj=obj.TNext) {
                        // Mobile silhouettes come from the completed native draw below.
                        if(obj is not (Static or Multi or Item) || obj.Graphic>=tiles.Length) continue;
                        // The opening is looked up before the draw filters so a
                        // candidate kept out by them this frame is still
                        // recorded: it must invalidate the cache when it enters.
                        if(!WindowLightTable.BuiltIn.TryGetValue(obj.Graphic,out var opening)) continue;
                        bool allowed=obj.AllowedToDraw && obj.Z<_maxZ;
                        int index=_speedWindowSources.Count;
                        _speedWindowSources.Add(new SpeedWindowSource(obj,obj.Graphic,obj.X,obj.Y,obj.Z,allowed,0,0,0,0));
                        if(!allowed) continue;
                        int patch=_speedWindowCache.Count,rayCount=_speedRayCache.Count;
                        int patchIn=inputs.Windows.Count,rayIn=inputs.Rays.Count;
                        CollectSpeedWindow(inputs,opening,obj,ray,view,windows);
                        for(int i=patchIn;i<inputs.Windows.Count;i++) _speedWindowCache.Add(inputs.Windows[i]);
                        for(int i=rayIn;i<inputs.Rays.Count;i++) _speedRayCache.Add(inputs.Rays[i]);
                        _speedWindowSources[index]=_speedWindowSources[index] with {
                            Patch=patch,Patches=_speedWindowCache.Count-patch,
                            Ray=rayCount,Rays=_speedRayCache.Count-rayCount };
                    }
                }
                _speedWindowKey=SpeedWindowKey(frame,ray,sky.Length,sky.Strength,RealtimeAmbientLevel(),view,windows,shafts,sun);
                _speedWindowKeyValid=true;
            }
        }
        long scanAt=System.Diagnostics.Stopwatch.GetTimestamp();
        SpeedShadowScanMs=(scanAt-physicalAt)*1000.0/System.Diagnostics.Stopwatch.Frequency;
        CollectSpeedStaticShadows(inputs,batcher,view,direction,sky.Length,sky.Strength);
        CollectSpeedMobileShadows(inputs,batcher,view,direction,sky.Length,sky.Strength,_polarSelected.AsSpan(0,selectedCount));
        long castAt=System.Diagnostics.Stopwatch.GetTimestamp();
        SpeedShadowCastMs=(castAt-scanAt)*1000.0/System.Diagnostics.Stopwatch.Frequency;
        // PORT DEVIATION (GUO): task 1136. Enhanced shadows exist this frame only with a sun shadow
        // (strength > 0) or a selected lamp shadow; at night with no lamp in reach there are none.
        GuoEffectPolicy.EnhancedShadowsProduced=(sun && sky.Strength>0) || selectedCount>0;
        GUO.Renderer.Lights.LightFrameTrace.Sky(sky.Strength,sun,inputs.Sun.Count);
        frame.RenderInputs=inputs.RenderCallback; frame.RenderPatches=inputs.PatchCallback; frame.ReleaseInputs=inputs.ReleaseCallback;
    }

    /// <summary>
    /// PORT DEVIATION (GUO): perf. True when the window/god-ray walk would
    /// produce exactly what its previous run did. Every input it reads is in
    /// <see cref="SpeedWindowKey"/>; each object it found with an opening is
    /// then re-checked live, so a candidate that changed tile, Z, graphic or
    /// draw state misses. Objects enter or leave a chunk only through
    /// Chunk.ObjectsVersion (in the key), and an in-place graphic change on a
    /// world object is a door/container icon, a seasonal static/multi (its
    /// mesh content stamp is in the key) or a UI object: none can become a
    /// window-opening graphic of the built-in table.
    /// </summary>
    private bool CanReuseSpeedWindows(in SpeedLightFrame frame,N2 ray,float length,float strength,float ambient,
        Transform2D view,bool windows,bool shafts,bool sun)
    {
        if(!_speedWindowKeyValid) return false;
        if(SpeedWindowKey(frame,ray,length,strength,ambient,view,windows,shafts,sun)!=_speedWindowKey) return false;
        for(int i=0;i<_speedWindowSources.Count;i++) {
            var source=_speedWindowSources[i];
            var obj=source.Obj;
            if(obj==null || obj.IsDestroyed) return false;
            bool allowed=obj.AllowedToDraw && obj.Z<_maxZ;
            if(obj.X!=source.X || obj.Y!=source.Y || obj.Z!=source.Z || obj.Graphic!=source.Graphic
                || allowed!=source.Allowed) return false;
        }
        return true;
    }

    /// <summary>PORT DEVIATION (GUO): perf. Puts the cached patches on the fresh, cleared inputs.</summary>
    private void ReplaySpeedWindows(SpeedShadowInputs inputs)
    {
        for(int i=0;i<_speedWindowSources.Count;i++) {
            var source=_speedWindowSources[i];
            for(int p=0;p<source.Patches;p++) inputs.Windows.Add(_speedWindowCache[source.Patch+p]);
            for(int r=0;r<source.Rays;r++) inputs.Rays.Add(_speedRayCache[source.Ray+r]);
        }
    }

    /// <summary>
    /// PORT DEVIATION (GUO): perf. Everything the window/god-ray walk reads
    /// besides the per-object state checked in <see cref="CanReuseSpeedWindows"/>:
    /// the shadow grid the roofs and ground come from, the camera draw offset
    /// and view (screen positions), the shard sun ray, the ambient level, the
    /// two toggles, the Z cutoff, the light set (the frame the patches are
    /// stamped for) and the visible chunk set with its content stamps.
    /// </summary>
    private ulong SpeedWindowKey(in SpeedLightFrame frame,N2 ray,float length,float strength,float ambient,
        Transform2D view,bool windows,bool shafts,bool sun)
    {
        static ulong Bits(float value)=>BitConverter.SingleToUInt32Bits(value);
        static ulong Mix(ulong hash,ulong value)=>unchecked((hash^value)*1099511628211UL);
        ulong hash=14695981039346656037UL;
        hash=Mix(hash,_shadowGridHash); hash=Mix(hash,_shadowGridContentHash);
        hash=Mix(hash,(uint)_offset.X); hash=Mix(hash,(uint)_offset.Y);
        hash=Mix(hash,Bits(view.X.X)); hash=Mix(hash,Bits(view.X.Y));
        hash=Mix(hash,Bits(view.Y.X)); hash=Mix(hash,Bits(view.Y.Y));
        hash=Mix(hash,Bits(view.Origin.X)); hash=Mix(hash,Bits(view.Origin.Y));
        hash=Mix(hash,Bits(ray.X)); hash=Mix(hash,Bits(ray.Y));
        hash=Mix(hash,Bits(length)); hash=Mix(hash,Bits(strength)); hash=Mix(hash,Bits(ambient));
        hash=Mix(hash,windows?1UL:0UL); hash=Mix(hash,shafts?1UL:0UL); hash=Mix(hash,sun?1UL:0UL);
        hash=Mix(hash,(uint)_maxZ);
        hash=Mix(hash,(uint)frame.Count);
        for(int i=0;i<frame.Count;i++) {
            var source=frame.Lights[i].Source;
            hash=Mix(hash,Bits(source.X)); hash=Mix(hash,Bits(source.Y)); hash=Mix(hash,Bits(source.Z));
            hash=Mix(hash,Bits(source.Radius)); hash=Mix(hash,Bits(source.Energy));
        }
        hash=Mix(hash,(uint)_visibleChunks.Count);
        for(int i=0;i<_visibleChunks.Count;i++) {
            var chunk=_visibleChunks[i];
            if(chunk==null || chunk.IsDestroyed) { hash=Mix(hash,1UL); continue; }
            hash=Mix(hash,(uint)chunk.X); hash=Mix(hash,(uint)chunk.Y);
            hash=Mix(hash,(uint)chunk.ObjectsVersion);
            hash=Mix(hash,(uint)chunk.Mesh.Land.ContentStamp);
            hash=Mix(hash,(uint)chunk.Mesh.Statics.ContentStamp);
        }
        return hash;
    }

    partial void DisposeSpeedShadows()
    {
        var inputs=_speedShadows;
        GuoEffectPolicy.EnhancedShadowsProduced=false;
        _speedShadows=null;
        _shadowGridHash=0;
        _shadowGridContentHash=0;
        // PORT DEVIATION (GUO): perf. The window cache is snapshot data of a
        // scene that is going away; the next adapter starts cold.
        _speedWindowKeyValid=false; _speedWindowKey=0;
        _speedWindowCache.Clear(); _speedRayCache.Clear(); _speedWindowSources.Clear();
        // Same queue discipline as OrderedWorldCapture.Dispose: outstanding
        // render callbacks retain the captured inputs until they have retired.
        // Release is idempotent with the core light target's ReleaseInputs.
        if(inputs!=null) RenderingServer.CallOnRenderThread(Callable.From(inputs.Release));
    }

    private void CollectSpeedWindow(SpeedShadowInputs inputs,WindowOpening opening,GameObject obj,N2 ray,Transform2D view,bool illuminate)
    {
        if(inputs.Windows.Count>=4096 || opening.Shape==OpeningShape.None) return;
        var faces=WallFaces.For(obj.Graphic);
        if(faces.Count==0) return;
        for(int i=0;i<faces.Count;i++) {
            var face=i==0 ? faces.First : faces.Second;
            N2 tangent=face.AlongX ? N2.UnitX : N2.UnitY;
            N2 normal=face.AlongX ? N2.UnitY : N2.UnitX;
            for(int side=0;side<2;side++) {
                float sign=side==0 ? 1 : -1;
                N2 inward=normal*sign;
                N2 origin=new N2(obj.X,obj.Y)+(face.AlongX ? new N2(.5f,face.Offset) : new N2(face.Offset,.5f));
                N2 inside=origin+inward*.6f,outside=origin-inward*.6f;
                bool covered=_rtField.IsRoofed((int)MathF.Floor(inside.X),(int)MathF.Floor(inside.Y));
                bool open=!_rtField.IsRoofed((int)MathF.Floor(outside.X),(int)MathF.Floor(outside.Y));
                float z=_rtField.GroundZ((int)MathF.Floor(inside.X),(int)MathF.Floor(inside.Y));
                if(!opening.TryProject(origin,tangent,inward,ray,out N2 width,out N2 depth)) continue;
                origin-=width*.5f;
                Vector2 lo=new(float.MaxValue,float.MaxValue),hi=new(float.MinValue,float.MinValue);
                for(int corner=0;corner<4;corner++) for(int upright=0;upright<2;upright++) {
                    N2 p=origin+width*(corner&1)+depth*((corner>>1)&1);
                    Vector2 pixel=view*new Vector2((p.X-p.Y)*22-_offset.X,(p.X+p.Y)*22-(z+upright*4)*4-_offset.Y);
                    lo=lo.Min(pixel); hi=hi.Max(pixel);
                }
                if(WindowLightPatch.TryCreate(opening,origin,z,tangent,inward,ray,covered,open,
                    // PORT DEVIATION (GUO): a night floor for the window colour.
                    // The patch was scaled by the day/night ambient, which is 0
                    // with Sun/moon brightness at 0%, so god rays went black and
                    // the option did nothing on a lamp-lit night. Windows still
                    // glow there; keep a fraction of the warm colour.
                    MathF.Max(RealtimeAmbientLevel(),0.35f),
                    new N4(lo.X-1,lo.Y-1,hi.X+1,hi.Y+1),new N4(1,.88f,.65f,1),out var patch)) {
                    if(illuminate) inputs.Windows.Add(patch);
                    N2 paneCentre=origin+width*.5f;
                    Vector2 source=view*new Vector2((paneCentre.X-paneCentre.Y)*22-_offset.X,(paneCentre.X+paneCentre.Y)*22-z*4-_offset.Y);
                    if(inputs.Rays.Count<WindowRayPatch.Limit
                        && ProfileManager.CurrentProfile?.AtmoShaftsEnabled == true
                        && WindowRayPatch.TryCreate(patch,source,inputs.SunEnabled,covered,open,out var shaft))
                        inputs.Rays.Add(shaft);
                }
            }
        }
    }
}
