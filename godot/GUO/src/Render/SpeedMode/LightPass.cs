// SPDX-License-Identifier: BSD-2-Clause
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Godot;
using GUO.Renderer.SpeedMode;
using GUO.Renderer.SpeedMode.PhysicalWorld;
using GUO.Renderer.Lights;
using RD=Godot.RenderingDevice;

namespace GUO.Renderer.DepthWorld;

// ADR-0048. All RD operations run on the admitted shared render thread.
internal sealed partial class OrderedWorldDevice
{
    [StructLayout(LayoutKind.Sequential)]
    private struct LightPush
    {
        internal Vector4 Rect,WorldRadius,ColourEnergy,ReachBounds,ScreenMode,OriginCurve,AmbientRoof,Unused;
        // PORT DEVIATION (GUO): x = the displacement fringe margin in pixels.
        // A static that displaces past its quad needs its new pixels lit.
        internal Vector4 Displacement;
    }
    private sealed class ReachGpu
    {
        internal Rid Texture,Set;
        internal int Revision;
    }
    private readonly Dictionary<RealtimeLightField.SpeedReach,ReachGpu> _speedReachGpu=new();
    private Rid _speedLight,_speedLightFramebuffer,_speedLightShader,_speedLightPipeline;
    private Rid _speedLightSet,_speedCurvesBuffer,_speedReachSampler,_speedAmbientSet;
    private Rid _speedShadowSet,_speedBoundPolar,_speedBoundSun;
    private Rid _speedBoundStructuralDepth,_speedBoundStructuralParameters,_speedEmptyStructuralParameters;
    private Rid _speedBoundLampDepth,_speedBoundLampParameters;
    private readonly Dictionary<(Rid,Rid,Rid),Rid> _speedMobileSets=new();
    private Action _speedReleaseInputs;
    private readonly float[] _speedCurves=new float[RealtimeLightEffects.FrameLightCap*36];
    internal Texture2Drd SpeedLightTexture { get; }=new();
    internal bool SpeedLightReady { get; private set; }
    internal static long SpeedLightDrawCalls,SpeedReachUploads;

    // PORT DEVIATION (GUO): static relief strength for the art-normal path.
    // 1 keeps the baked slope, 3 is the default clearly exaggerated look.
    // Session only: -normalstrength or --normal-strength set it, and it is
    // never written to the profile. Ignored while SpeedModeNormalMaps is off.
    internal const float DefaultNormalStrength = 3f;
    // 0 is a real off: the shader falls back to the class-based facing. This
    // makes -normalstrength 0 a true A/B instead of clamping to 1.
    internal const float MinNormalStrength = 0f;
    internal const float MaxNormalStrength = 32f;
    internal static float NormalStrength = DefaultNormalStrength;
    // PORT DEVIATION (GUO): true when -normalstrength set it for this session,
    // so the persisted profile value does not overwrite an explicit flag.
    internal static bool NormalStrengthFromFlag;
    // PORT DEVIATION (GUO): change-only proof the push carries the value.
    private static string _lastLightNormalKey;
    private static int _lastMaskMode=-1;
    // PORT DEVIATION (GUO): the active diagnostic mask (0 = off), shared with the
    // frame build so debug quads can cover the whole viewport.
    internal static int LightMaskMode => _lastMaskMode<0 ? (int.TryParse(System.Environment.GetEnvironmentVariable("GUO_LIGHTMASK"),out int m) ? Math.Clamp(m,0,7) : 0) : _lastMaskMode;

    private void EnsureLightRT()
    {
        if(_speedLight.IsValid) return;
        if(!SurfaceReady) throw new InvalidOperationException("Light pass requires this frame's surface.");
        if(!_rd.TextureIsFormatSupportedForUsage(RD.DataFormat.R8G8Unorm,RD.TextureUsageBits.SamplingBit|RD.TextureUsageBits.CanUpdateBit))
            throw new NotSupportedException("Lighting speed mode requires updateable R8G8 reach textures.");
        using var format=new RDTextureFormat { Width=(uint)Size.X,Height=(uint)Size.Y,Depth=1,
            ArrayLayers=1,Mipmaps=1,TextureType=RD.TextureType.Type2D,Format=RD.DataFormat.R16G16B16A16Sfloat,
            UsageBits=RD.TextureUsageBits.ColorAttachmentBit|RD.TextureUsageBits.SamplingBit|RD.TextureUsageBits.CanCopyFromBit };
        using var view=new RDTextureView();
        _speedLight=_rd.TextureCreate(format,view);
        Require(_speedLight,"speed light target");
        GUO.Renderer.Lights.LightFrameTrace.Note("speed light target",
            $"create {Size.X}x{Size.Y}");
        _speedLightFramebuffer=_rd.FramebufferCreate(new Godot.Collections.Array<Rid> { _speedLight });
        Require(_speedLightFramebuffer,"speed light framebuffer");
        _speedLightShader=SpeedProgramRT("light_vertex.glsl.txt","light_fragment.glsl.txt");
        using var raster=new RDPipelineRasterizationState { CullMode=RD.PolygonCullMode.Disabled };
        using var samples=new RDPipelineMultisampleState();
        using var depth=new RDPipelineDepthStencilState();
        using var attachment=new RDPipelineColorBlendStateAttachment { EnableBlend=true,
            SrcColorBlendFactor=RD.BlendFactor.One,DstColorBlendFactor=RD.BlendFactor.One,
            SrcAlphaBlendFactor=RD.BlendFactor.One,DstAlphaBlendFactor=RD.BlendFactor.One,
            WriteR=true,WriteG=true,WriteB=true,WriteA=true };
        using var blend=new RDPipelineColorBlendState { Attachments=new Godot.Collections.Array<RDPipelineColorBlendStateAttachment> { attachment } };
        _speedLightPipeline=_rd.RenderPipelineCreate(_speedLightShader,_rd.FramebufferGetFormat(_speedLightFramebuffer),
            RD.InvalidId,RD.RenderPrimitive.Triangles,raster,samples,depth,blend);
        Require(_speedLightPipeline,"speed light pipeline");
        _speedCurvesBuffer=_rd.StorageBufferCreate((uint)(_speedCurves.Length*4));
        Require(_speedCurvesBuffer,"speed curves buffer");
        using var surface=SamplerUniform(new RDUniform { UniformType=RD.UniformType.SamplerWithTexture,Binding=0 },_surfaceColor);
        using var curves=new RDUniform { UniformType=RD.UniformType.StorageBuffer,Binding=1 };
        curves.AddId(_speedCurvesBuffer);
        // PORT DEVIATION (GUO): the art-normal attachment. Off, nothing reads
        // binding 2; the G-buffer's class-based facing is unchanged. The DEBUG
        // sky-terms fixture hands in a synthetic surface only, so fall back to
        // the colour buffer there.
        using var normal=SamplerUniform(new RDUniform { UniformType=RD.UniformType.SamplerWithTexture,Binding=2 },
            _surfaceNormal.IsValid ? _surfaceNormal : _surfaceColor);
        _speedLightSet=_rd.UniformSetCreate(new Godot.Collections.Array<RDUniform> { surface,curves,normal },_speedLightShader,0);
        Require(_speedLightSet,"speed surface/curves set");
        using var sampler=new RDSamplerState { MinFilter=RD.SamplerFilter.Linear,MagFilter=RD.SamplerFilter.Linear,
            RepeatU=RD.SamplerRepeatMode.ClampToEdge,RepeatV=RD.SamplerRepeatMode.ClampToEdge };
        _speedReachSampler=_rd.SamplerCreate(sampler);
        Require(_speedReachSampler,"speed reach sampler");
        using var placeholder=new RDUniform { UniformType=RD.UniformType.SamplerWithTexture,Binding=0 };
        placeholder.AddId(_speedReachSampler); placeholder.AddId(_surfaceColor);
        _speedAmbientSet=_rd.UniformSetCreate(new Godot.Collections.Array<RDUniform> { placeholder },_speedLightShader,1);
        Require(_speedAmbientSet,"speed ambient set");
        SpeedLightTexture.TextureRdRid=_speedLight;
    }

#if DEBUG
    // Fixture-only baseline: compile the original ambient output in a new device.
    internal static bool ProbeLegacyAmbientOutput;
#endif
    private Rid SpeedProgramRT(string vertex,string fragment)
    {
        // PORT DEVIATION (GUO): production uses the sky-light + screen-space AO
        // output. It used to be swapped in only under #if DEBUG, so release
        // builds silently lost AO and the sky terms; only the probe baseline
        // compiles the legacy expression now.
        string ambientOutput=SkyLightTerms.OutputGlsl;
#if DEBUG
        if(ProbeLegacyAmbientOutput) ambientOutput="light=vec4(pc.ambient_roof.rgb*(roof*sun),1); return;";
#endif
#if GUO_LABS
        ambientOutput=GUO.Labs.LightingStudy.LightingStudy.AmbientGlsl+ambientOutput;
#endif
        // PORT DEVIATION (GUO): diagnostic light masks. GUO_LIGHTMASK=1..7 turns
        // the light pass into a labelled mask instead of shading; restart picks
        // it up. 1 surface class, 2 visibility/shadow/side, 3 wall-between side,
        // 4 art normal, 5 falloff, 6 reach, 7 which light paints the pixel.
        int maskMode=0;
        if(int.TryParse(System.Environment.GetEnvironmentVariable("GUO_LIGHTMASK"),out int mm)) maskMode=Math.Clamp(mm,0,7);
        if(maskMode!=_lastMaskMode) { _lastMaskMode=maskMode; GD.Print($"[lightmask] mode={maskMode}"); }
        using var source=new RDShaderSource { Language=RD.ShaderLanguage.Glsl,
            SourceVertex=SpeedShader(vertex),SourceFragment=SpeedShader(fragment).Replace("#version 450", "#version 450\n#define GUO_LIGHTMASK "+maskMode)
                .Replace("// STRUCTURAL_LAMP_SAMPLING",StructuralLampDepthRd.SamplingGlsl)
                .Replace("// AMBIENT_LIGHT_OUTPUT",ambientOutput) };
        using var code=_rd.ShaderCompileSpirVFromSource(source);
        if(!string.IsNullOrEmpty(code.CompileErrorVertex)||!string.IsNullOrEmpty(code.CompileErrorFragment))
            throw new InvalidOperationException(code.CompileErrorVertex+code.CompileErrorFragment);
        var shader=_rd.ShaderCreateFromSpirV(code,"guo_speed_light");
        Require(shader,"speed light shader"); return shader;
    }

    private Rid ReachSetRT(RealtimeLightField.SpeedReach reach)
    {
        if(!_speedReachGpu.TryGetValue(reach,out var gpu))
        {
            gpu=new ReachGpu();
            using var format=new RDTextureFormat { Width=(uint)reach.Side,Height=(uint)reach.Side,Depth=1,
                ArrayLayers=1,Mipmaps=1,TextureType=RD.TextureType.Type2D,Format=RD.DataFormat.R8G8Unorm,
                UsageBits=RD.TextureUsageBits.SamplingBit|RD.TextureUsageBits.CanUpdateBit };
            using var view=new RDTextureView();
            gpu.Texture=_rd.TextureCreate(format,view,new Godot.Collections.Array<byte[]> { reach.Pixels });
            Require(gpu.Texture,"speed reach texture");
            using var uniform=new RDUniform { UniformType=RD.UniformType.SamplerWithTexture,Binding=0 };
            uniform.AddId(_speedReachSampler); uniform.AddId(gpu.Texture);
            gpu.Set=_rd.UniformSetCreate(new Godot.Collections.Array<RDUniform> { uniform },_speedLightShader,1);
            Require(gpu.Set,"speed reach set");
            gpu.Revision=reach.Revision; _speedReachGpu.Add(reach,gpu); SpeedReachUploads++;
        }
        else if(gpu.Revision!=reach.Revision)
        {
            if(_rd.TextureUpdate(gpu.Texture,0,reach.Pixels)!=Error.Ok)
                throw new InvalidOperationException("Cannot update speed reach texture.");
            gpu.Revision=reach.Revision; SpeedReachUploads++;
        }
        return gpu.Set;
    }

    private Rid BindShadowInputsRT(SpeedLightFrame frame,Rid mobile=default,Rid lampDepth=default,Rid lampParameters=default)
    {
        Rid polar=frame.LampShadowAtlas.IsValid ? frame.LampShadowAtlas : _surfaceColor;
        Rid sun=frame.SunMask.IsValid ? frame.SunMask : _surfaceColor;
        Rid structuralDepth=frame.StructuralSunDepth.IsValid ? frame.StructuralSunDepth : _surfaceColor;
        if(!_speedEmptyStructuralParameters.IsValid) {
            // Zero-ready header makes the fallback sampler unreachable in GLSL.
            _speedEmptyStructuralParameters=_rd.StorageBufferCreate(132,new byte[132]);
            Require(_speedEmptyStructuralParameters,"empty structural parameters");
        }
        Rid structuralParameters=frame.StructuralSunParameters.IsValid ? frame.StructuralSunParameters : _speedEmptyStructuralParameters;
        lampDepth=lampDepth.IsValid ? lampDepth : _surfaceColor;
        lampParameters=lampParameters.IsValid ? lampParameters : _speedEmptyStructuralParameters;
        // PORT DEVIATION (GUO): the key carries every input now, so a per-light
        // lamp depth cannot invalidate sets created earlier in the same frame.
        if(_speedMobileSets.Count>192) {
            foreach(var set in _speedMobileSets.Values) if(_rd.UniformSetIsValid(set)) _rd.FreeRid(set);
            _speedMobileSets.Clear();
        }
        _speedBoundPolar=polar; _speedBoundSun=sun;
        _speedBoundStructuralDepth=structuralDepth; _speedBoundStructuralParameters=structuralParameters;
        _speedBoundLampDepth=lampDepth; _speedBoundLampParameters=lampParameters;
        var key=(mobile,lampDepth,lampParameters);
        if(_speedMobileSets.TryGetValue(key,out var cached) && _rd.UniformSetIsValid(cached)) return cached;
        using var a=SamplerUniform(new RDUniform { UniformType=RD.UniformType.SamplerWithTexture,Binding=0 },polar);
        using var b=SamplerUniform(new RDUniform { UniformType=RD.UniformType.SamplerWithTexture,Binding=1 },sun);
        using var c=SamplerUniform(new RDUniform { UniformType=RD.UniformType.SamplerWithTexture,Binding=2 },mobile.IsValid ? mobile : _surfaceColor);
        using var d=SamplerUniform(new RDUniform { UniformType=RD.UniformType.SamplerWithTexture,Binding=3 },structuralDepth);
        using var e=new RDUniform { UniformType=RD.UniformType.StorageBuffer,Binding=4 };
        e.AddId(structuralParameters);
        using var f=SamplerUniform(new RDUniform { UniformType=RD.UniformType.SamplerWithTexture,Binding=5 },lampDepth);
        using var g=new RDUniform { UniformType=RD.UniformType.StorageBuffer,Binding=6 };
        g.AddId(lampParameters);
        _speedShadowSet=_rd.UniformSetCreate(new Godot.Collections.Array<RDUniform> { a,b,c,d,e,f,g },_speedLightShader,2);
        Require(_speedShadowSet,"speed shadow inputs");
        _speedMobileSets[key]=_speedShadowSet;
        return _speedShadowSet;
    }

    internal void RenderLightsRT(SpeedLightFrame frame)
    {
        SpeedLightReady=false;
        if(!SurfaceReady || frame.Origin!=SurfaceOrigin) throw new InvalidOperationException("Mismatched light/surface ticket.");
        try
        {
            EnsureLightRT();
            // PORT DEVIATION (GUO): per-pixel normal facing (option).
            bool normalMaps = Configuration.ProfileManager.CurrentProfile?.SpeedModeNormalMaps == true;
            float normalStrength = normalMaps
                ? Math.Clamp(NormalStrength, MinNormalStrength, MaxNormalStrength) : 0f;
            // Change-only proof that the push block carries the value at the
            // same offset the fragment reads. 144 = 9 vec4 = the GLSL block.
            string normalKey = $"nm={normalMaps}|s={normalStrength}";
            if (normalKey != _lastLightNormalKey)
            {
                _lastLightNormalKey = normalKey;
                GD.Print($"[light] normalMaps={normalMaps} normalStrength={normalStrength} " +
                    $"origin_curve_w={normalStrength} pushBytes={Marshal.SizeOf<LightPush>()} " +
                    "shaderBlock=144");
            }
            // PORT DEVIATION (GUO): screen-space ambient occlusion (option).
            bool ambientOcclusion = Configuration.ProfileManager.CurrentProfile?.SpeedModeAmbientOcclusion == true;
            if(_speedReleaseInputs!=frame.ReleaseInputs) { _speedReleaseInputs?.Invoke(); _speedReleaseInputs=frame.ReleaseInputs; }
            frame.TargetSize=Size;
            frame.ReceiverSurface=_surfaceColor;
            frame.RenderInputs?.Invoke(_rd,frame);
            // PORT DEVIATION (GUO): the viewer in field tiles, in the spare
            // Displacement.yz (w flags it valid), for the wall-face side test.
            var viewerLocal=frame.ViewerTile-new Vector2(frame.Origin.X,frame.Origin.Y);
            Rid ambientShadows=BindShadowInputsRT(frame);
            if(_speedReachGpu.Count>512) ClearReachGpuRT();
            // Resolve/update all resources before opening the draw list.
            Span<Rid> sets=stackalloc Rid[frame.Count];
            Span<Rid> shadows=stackalloc Rid[frame.Count];
            bool customCurves=false;
            for(int i=0;i<frame.Count;i++)
            {
                ref var light=ref frame.Lights[i];
                sets[i]=ReachSetRT(light.Reach);
                // PORT DEVIATION (GUO): this light's own 3D depth atlas.
                Rid lampDepth3d=i<frame.Lamp3dCount ? frame.Lamp3dDepth[i] : default;
                Rid lampParams3d=i<frame.Lamp3dCount ? frame.Lamp3dParameters[i] : default;
                shadows[i]=BindShadowInputsRT(frame,light.MobileShadow,lampDepth3d,lampParams3d);
                if(light.Source.CustomCurve is { Length:>1 } custom) {
                    customCurves=true;
                    for(int j=0;j<33;j++) _speedCurves[i*36+j]=RealtimeLightProfiles.Evaluate(LightCurve.Custom,j/32f,custom);
                }
            }
            if(customCurves) Upload(_speedCurvesBuffer,MemoryMarshal.AsBytes(_speedCurves.AsSpan(0,frame.Count*36)),0);
            // With no lights, a valid bound reach descriptor is still required by
            // the shared shader. Use the surface as an unused sampler in ambient mode.
            {
                // Godot's Colors.Transparent is transparent WHITE; additive HDR
                // must start with zero RGB as well as zero alpha.
                _clear[0]=new Color(0,0,0,0);
                long list=_rd.DrawListBegin(_speedLightFramebuffer,RD.DrawFlags.ClearColor0,_clear);
                if(list==RD.InvalidId) throw new InvalidOperationException("Cannot open speed light draw list.");
                try
                {
                    _rd.DrawListBindRenderPipeline(list,_speedLightPipeline);
                    _rd.DrawListBindUniformSet(list,_speedLightSet,0);
                    _rd.DrawListBindUniformSet(list,ambientShadows,2);
                    _rd.DrawListBindUniformSet(list,frame.Count>0 ? sets[0] : _speedAmbientSet,1);
                    Span<LightPush> push=stackalloc LightPush[1];
                    push[0]=new LightPush { Rect=new Vector4(0,0,Size.X,Size.Y),
                        ScreenMode=new Vector4(Size.X,Size.Y,-1,0),
                        OriginCurve=new Vector4(0,0,0,SkyLightTerms.QuantizedSunBudget(frame.SunShadowStrength)),
                        AmbientRoof=new Vector4(frame.Ambient.X,frame.Ambient.Y,frame.Ambient.Z,frame.RoofShare),
                        Unused=new Vector4(-1,frame.ShadowSoftnessTenths,ambientOcclusion ? 1 : 0,frame.SunMask.IsValid ? 1 : 0),
                        Displacement=new Vector4(_displacementActive ? 12f*EffectiveDisplacement() : 0f,
                            viewerLocal.X,viewerLocal.Y,1f) };
#if DEBUG
                    push[0].ScreenMode.W=frame.AmbientProbeTerm;
#endif
                    _rd.DrawListSetPushConstant(list,MemoryMarshal.AsBytes(push),144);
                    _rd.DrawListDraw(list,false,1,6); SpeedLightDrawCalls++;
                    for(int i=0;i<frame.Count;i++)
                    {
                        ref var light=ref frame.Lights[i]; var source=light.Source;
                        var reach=light.Reach; float r=light.PixelRadius;
                        push[0]=new LightPush {
                            Rect=new Vector4(light.PixelCentre.X-r,light.PixelCentre.Y-r,r*2,r*2),
                            WorldRadius=new Vector4(source.X+source.OffsetX+0.5f-frame.Origin.X,
                                source.Y+source.OffsetY+0.5f-frame.Origin.Y,source.Z+10,source.Radius),
                            ColourEnergy=new Vector4(source.Color.R,source.Color.G,source.Color.B,source.Energy*light.Flicker),
                            ReachBounds=new Vector4(reach.X,reach.Y,reach.Side/(float)reach.Scale,reach.Side/(float)reach.Scale),
                            ScreenMode=new Vector4(Size.X,Size.Y,i,light.MobileShadow.IsValid ? 1 : 0),
                            OriginCurve=new Vector4(frame.Origin.X,frame.Origin.Y,(int)source.Curve,
                                normalStrength),
                            Unused=new Vector4(light.ShadowRow,frame.ShadowSoftnessTenths,(i<frame.Lamp3dCount && frame.Lamp3dDepth[i].IsValid) ? 1 : 0,
                                Math.Clamp(GUO.Configuration.ProfileManager.CurrentProfile?.LightShafts ?? 0,0,100)*0.01f),
                            AmbientRoof=new Vector4(frame.Specular,Math.Clamp(frame.Gloss,1f,100f),frame.FloorNormalRelief,ambientOcclusion ? 1 : 0),
                            Displacement=new Vector4(_displacementActive ? 12f*EffectiveDisplacement() : 0f,
                            viewerLocal.X,viewerLocal.Y,1f) };
                        _rd.DrawListBindUniformSet(list,sets[i],1);
                        _rd.DrawListBindUniformSet(list,shadows[i],2);
                        _rd.DrawListSetPushConstant(list,MemoryMarshal.AsBytes(push),144);
                        _rd.DrawListDraw(list,false,1,6); SpeedLightDrawCalls++;
                    }
                }
                finally { _rd.DrawListEnd(); }
            }
            SpeedLightReady=true;
            frame.RenderPatches?.Invoke(_rd,_speedLightFramebuffer,_surfaceColor,frame.Origin,Size);
            _speedOutput=_speedLight;
            // Presentation and publication occur after optional soften, so no
            // consumer observes the unbounded intermediate HDR accumulator.
        }
        catch { DisposeLightRT("render failure"); throw; }
    }

    private void ClearReachGpuRT()
    {
        foreach(var gpu in _speedReachGpu.Values) { FreeSpeedSet(ref gpu.Set); Free(ref gpu.Texture); }
        _speedReachGpu.Clear();
    }
    internal byte[] ReadSpeedLightRT()=>_rd.TextureGetData(_speedOutput,0);
    // Fixture-only: what the RS wrapper currently borrows, and whether the device still owns it.
    internal Rid SpeedLightPublishedRid=>SpeedLightTexture.TextureRdRid;
    internal bool SpeedLightPublishedLive=>_rd!=null && SpeedLightPublishedRid.IsValid && _rd.TextureIsValid(SpeedLightPublishedRid);
    internal byte[] ReadSpeedLightPublishedRT()=>_rd.TextureGetData(SpeedLightPublishedRid,0);
    internal void DisableLightRT()
    {
        DisposeLightRT("disable");
        if(SurfaceReady) SpeedModeBindings.PublishSurface(this,SurfaceTexture,SurfaceOrigin,Size);
        else SpeedModeBindings.Clear(this);
    }
    // PORT DEVIATION (GUO) task 1152: a size change retires the light target inside the frame's render-thread
    // transaction, after the canvas already queued SpeedLightTexture's RS wrapper. Like Presenter, the wrapper is
    // kept across that replacement (it is re-pointed when the light pass renders again; SpeedLightReady stays
    // false and the compose item stays hidden until then) instead of being reset to an empty texture.
    private bool _keepSpeedLightWrapper;
    private void DisposeLightRT(string reason = "retire")
    {
        SpeedLightReady=false;
        GUO.Renderer.Lights.LightFrameTrace.Note("speed pass", $"disposed ({reason})");
        // PORT DEVIATION (GUO): the Texture2Drd wrapper owns the published RID.
        // After the soften/presentation pass the wrapper points at the
        // presentation target, not at _speedLight. Detach that target before
        // disposing the pass (otherwise the pass frees it and the next
        // TextureRdRid assignment frees the stale RID again, which left the
        // light target invalid and the world black).
        bool published = _lightPresentation != null && SpeedLightTexture.TextureRdRid.IsValid
            && SpeedLightTexture.TextureRdRid == _lightPresentation.Output;
        if(published) _lightPresentation.DetachTarget();
        if(!_keepSpeedLightWrapper) SpeedLightTexture.TextureRdRid=default;
        DisposeLightPresentationRT();
        DisposeSoftenRT();
        if(_rd==null) return;
        ClearReachGpuRT();
        foreach(var set in _speedMobileSets.Values) if(_rd.UniformSetIsValid(set)) _rd.FreeRid(set);
        _speedMobileSets.Clear(); _speedShadowSet=_speedBoundPolar=_speedBoundSun=default;
        _speedBoundStructuralDepth=_speedBoundStructuralParameters=default;
        _speedBoundLampDepth=_speedBoundLampParameters=default;
        Free(ref _speedEmptyStructuralParameters);
        _speedReleaseInputs?.Invoke(); _speedReleaseInputs=null;
        FreeSpeedSet(ref _speedLightSet); FreeSpeedSet(ref _speedAmbientSet); Free(ref _speedCurvesBuffer); Free(ref _speedReachSampler);
        Free(ref _speedLightPipeline); Free(ref _speedLightShader);
        Free(ref _speedLightFramebuffer); Free(ref _speedLight);
    }
}
