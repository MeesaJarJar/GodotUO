// SPDX-License-Identifier: BSD-2-Clause
// GUO-owned: additive volumetric scattering for lamps. Every pixel of a lamp's
// screen box marches in world space from its receiver toward the lamp and
// accumulates visibility from that lamp's own 3D depth atlas, so the beam is
// occluded by walls exactly like the shadows. No screen-space mask, no decal.
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Godot;
using RD = Godot.RenderingDevice;

namespace GUO.Renderer.SpeedMode.PhysicalWorld;

internal sealed class LampRayPassRd : IDisposable
{
    /// <summary>One lamp: its 3D depth atlas, parameters and screen footprint.</summary>
    internal readonly record struct Ray(Rid Depth, Rid Parameters, Vector4 Box, Vector4 Colour, float Shaft, float WorldRadius);

    private RD _rd;
    private Rid _shader, _pipeline, _sampler;
    private Rid _boundSurface;
    private long _format = -1;
    private readonly Dictionary<(Rid, Rid, Rid), Rid> _sets = new();
    private int _frame;
    private readonly byte[] _push = new byte[64];

    internal bool Ready { get; private set; }
    internal int DrawCalls { get; private set; }
    internal string Failure { get; private set; }

    internal bool Draw(RD rd, Rid framebuffer, Rid surface, Vector2I origin, Vector2I size,
        ReadOnlySpan<Ray> rays, float strength)
    {
        Ready = false;
        if (strength <= 0.001f || rays.Length == 0 || !surface.IsValid) return false;
        try
        {
            _rd = rd ?? throw new NotSupportedException("Lamp rays need the light RenderingDevice.");
            Ensure(framebuffer);
            _boundSurface = surface;
            _frame++;
            if (_sets.Count > 64)
            {
                foreach (Rid set in _sets.Values) if (_rd.UniformSetIsValid(set)) _rd.FreeRid(set);
                _sets.Clear();
            }
            long list = _rd.DrawListBegin(framebuffer, (RD.DrawFlags)0, null, 1.0f);
            if (list == RD.InvalidId) throw new InvalidOperationException("lamp ray draw list failed");
            try
            {
                _rd.DrawListBindRenderPipeline(list, _pipeline);
                foreach (ref readonly Ray ray in rays)
                {
                    Rid set = RaySet(ray);
                    if (!set.IsValid) continue;
                    WritePush(origin, size, ray, strength);
                    _rd.DrawListSetPushConstant(list, _push, (uint)_push.Length);
                    _rd.DrawListBindUniformSet(list, set, 0);
                    _rd.DrawListDraw(list, false, 1, 6);
                    DrawCalls++;
                }
            }
            finally { _rd.DrawListEnd(); }
            Ready = true;
            return true;
        }
        catch (Exception e)
        {
            Failure = e.Message;
            GD.PrintErr("[lamp-rays] disabled: " + e.Message);
            Dispose();
            return false;
        }
    }

    private void WritePush(Vector2I origin, Vector2I size, in Ray ray, float strength)
    {
        // screen, box, colour (rgb, shaft), args (radius, steps, originX, originY)
        var screen = MemoryMarshal.AsBytes(new Vector4[] { new(size.X, size.Y, 0, 0) }.AsSpan());
        screen.CopyTo(_push.AsSpan(0));
        var box = MemoryMarshal.AsBytes(new Vector4[] { ray.Box }.AsSpan());
        box.CopyTo(_push.AsSpan(16));
        var colour = MemoryMarshal.AsBytes(new Vector4[] { new(ray.Colour.X, ray.Colour.Y, ray.Colour.Z, ray.Shaft * strength) }.AsSpan());
        colour.CopyTo(_push.AsSpan(32));
        var args = MemoryMarshal.AsBytes(new Vector4[] { new Vector4(ray.WorldRadius, 14, origin.X, origin.Y) }.AsSpan());
        args.CopyTo(_push.AsSpan(48));
    }

    private void Ensure(Rid framebuffer)
    {
        if (!_shader.IsValid)
        {
            using var source = new RDShaderSource { Language = RD.ShaderLanguage.Glsl,
                SourceVertex = VertexGlsl, SourceFragment = FragmentGlsl };
            using RDShaderSpirV spirv = _rd.ShaderCompileSpirVFromSource(source, true);
            if (!string.IsNullOrEmpty(spirv.CompileErrorVertex) || !string.IsNullOrEmpty(spirv.CompileErrorFragment))
                throw new InvalidOperationException(spirv.CompileErrorVertex + spirv.CompileErrorFragment);
            _shader = _rd.ShaderCreateFromSpirV(spirv, "guo_lamp_rays");
            Require(_shader, "lamp ray shader");
            using var sampler = new RDSamplerState { MagFilter = RD.SamplerFilter.Nearest,
                MinFilter = RD.SamplerFilter.Nearest, MipFilter = RD.SamplerFilter.Nearest,
                RepeatU = RD.SamplerRepeatMode.ClampToEdge, RepeatV = RD.SamplerRepeatMode.ClampToEdge, MaxLod = 0 };
            _sampler = _rd.SamplerCreate(sampler);
            Require(_sampler, "lamp ray sampler");
        }
        long format = _rd.FramebufferGetFormat(framebuffer);
        if (_pipeline.IsValid && format == _format) return;
        Free(ref _pipeline);
        using var raster = new RDPipelineRasterizationState { CullMode = RD.PolygonCullMode.Disabled };
        using var samples = new RDPipelineMultisampleState { SampleCount = RD.TextureSamples.Samples1 };
        using var depth = new RDPipelineDepthStencilState { EnableDepthTest = false, EnableDepthWrite = false };
        using var attachment = new RDPipelineColorBlendStateAttachment { EnableBlend = true,
            SrcColorBlendFactor = RD.BlendFactor.One, DstColorBlendFactor = RD.BlendFactor.One, ColorBlendOp = RD.BlendOperation.Add,
            SrcAlphaBlendFactor = RD.BlendFactor.One, DstAlphaBlendFactor = RD.BlendFactor.One, AlphaBlendOp = RD.BlendOperation.Add,
            WriteR = true, WriteG = true, WriteB = true, WriteA = false };
        using var blend = new RDPipelineColorBlendState { Attachments = new Godot.Collections.Array<RDPipelineColorBlendStateAttachment> { attachment } };
        _pipeline = _rd.RenderPipelineCreate(_shader, format, RD.InvalidId, RD.RenderPrimitive.Triangles,
            raster, samples, depth, blend, (RD.PipelineDynamicStateFlags)0, 0, new Godot.Collections.Array<RDPipelineSpecializationConstant>());
        Require(_pipeline, "lamp ray pipeline");
        _format = format;
    }

    private Rid RaySet(in Ray ray)
    {
        var key = (ray.Depth, ray.Parameters, _boundSurface);
        if (_sets.TryGetValue(key, out Rid cached) && _rd.UniformSetIsValid(cached)) return cached;
        if (!_rd.TextureIsValid(ray.Depth) || !_rd.TextureIsValid(_boundSurface)) return default;
        using var surface = new RDUniform { UniformType = RD.UniformType.SamplerWithTexture, Binding = 0 };
        surface.AddId(_sampler); surface.AddId(_boundSurface);
        using var depth = new RDUniform { UniformType = RD.UniformType.SamplerWithTexture, Binding = 1 };
        depth.AddId(_sampler); depth.AddId(ray.Depth);
        using var parameters = new RDUniform { UniformType = RD.UniformType.StorageBuffer, Binding = 2 };
        parameters.AddId(ray.Parameters);
        Rid set = _rd.UniformSetCreate(new Godot.Collections.Array<RDUniform> { surface, depth, parameters }, _shader, 0);
        if (!set.IsValid) return default;
        _sets[key] = set;
        return set;
    }

    private static void Require(Rid rid, string name)
    { if (!rid.IsValid) throw new InvalidOperationException("Could not create " + name + "."); }
    private void Free(ref Rid rid) { if (rid.IsValid) _rd?.FreeRid(rid); rid = default; }

    public void Dispose()
    {
        Ready = false;
        if (_rd != null)
        {
            foreach (Rid set in _sets.Values) if (_rd.UniformSetIsValid(set)) _rd.FreeRid(set);
            _sets.Clear();
            Free(ref _pipeline); Free(ref _sampler); Free(ref _shader);
        }
        _boundSurface = default; _format = -1; _frame = 0;
    }

    private const string VertexGlsl = """
        #version 450
        layout(push_constant,std430) uniform Frame { vec4 screen; vec4 box; vec4 colour; vec4 args; } pc;
        void main() {
            const vec2 corner[6] = vec2[](vec2(0,0),vec2(1,0),vec2(0,1),vec2(1,0),vec2(1,1),vec2(0,1));
            vec2 pixel = pc.box.xy + corner[gl_VertexIndex] * pc.box.zw;
            gl_Position = vec4(pixel / pc.screen.xy * 2.0 - 1.0, 0.0, 1.0);
        }
        """;

    private const string FragmentGlsl = """
        #version 450
        // One nearest surface fetch plus a bounded world-space march per pixel.
        layout(set=0,binding=0) uniform sampler2D surface_buffer;
        layout(set=0,binding=1) uniform sampler2D lamp_depth;
        layout(set=0,binding=2,std430) readonly buffer PhysicalLamp {
            vec4 lamp; vec4 info; vec4 bounds; vec4 domain; vec4 origin; uint known[];
        } physical_lamp;
        layout(push_constant,std430) uniform Frame { vec4 screen; vec4 box; vec4 colour; vec4 args; } pc;
        layout(location=0) out vec4 light;

        // The light pass's six-face projection, reused for the march.
        float lamp_visible(vec3 position) {
            if(physical_lamp.domain.w<0.5) return 1.0;
            vec3 p=position-physical_lamp.lamp.xyz;
            p.z*=0.12856487;
            vec3 a=abs(p);
            int face=(a.x>=a.y && a.x>=a.z)?(p.x>=0.0?0:1):(a.y>=a.z?(p.y>=0.0?2:3):(p.z>=0.0?4:5));
            vec3 fwd,right,up;
            if(face==0){fwd=vec3(1,0,0);right=vec3(0,-1,0);up=vec3(0,0,1);}
            else if(face==1){fwd=vec3(-1,0,0);right=vec3(0,1,0);up=vec3(0,0,1);}
            else if(face==2){fwd=vec3(0,1,0);right=vec3(1,0,0);up=vec3(0,0,1);}
            else if(face==3){fwd=vec3(0,-1,0);right=vec3(-1,0,0);up=vec3(0,0,1);}
            else if(face==4){fwd=vec3(0,0,1);right=vec3(1,0,0);up=vec3(0,-1,0);}
            else {fwd=vec3(0,0,-1);right=vec3(1,0,0);up=vec3(0,1,0);}
            float major=dot(fwd,p);
            if(major<physical_lamp.info.y || major>=physical_lamp.info.z) return 1.0;
            vec2 uv=vec2(dot(right,p),dot(up,p))/(major*physical_lamp.info.w)*0.5+0.5;
            float inset=0.5/physical_lamp.info.x;
            uv=clamp(uv,vec2(inset),vec2(1.0-inset));
            vec2 atlasUv=(vec2(float(face%3),float(face/3))+uv)*vec2(1.0/3.0,1.0/2.0);
            float depth=major/physical_lamp.info.z;
            float d=textureLod(lamp_depth,atlasUv,0.0).r;
            return d<depth-physical_lamp.domain.z ? 0.0 : 1.0;
        }

        void main() {
            vec4 surface=texelFetch(surface_buffer,ivec2(gl_FragCoord.xy),0);
            int kind=int(surface.w+0.5)&15;
            if(kind==0) discard;
            vec3 from=surface.xyz;
            vec3 to=physical_lamp.lamp.xyz;
            int steps=max(1,int(pc.args.y));
            // Uniform density along the segment, eased so the beam brightens near
            // the lamp and fades where the air is unlit.
            float sum=0.0, weight=0.0;
            for(int i=1;i<=steps;i++) {
                float t=float(i)/float(steps+1);
                float w=1.0-0.55*t;
                sum+=lamp_visible(mix(from,to,t))*w;
                weight+=w;
            }
            float haze=sum/max(0.0001,weight);
            // The halo fades with the pixel's screen distance from the lamp, so
            // it always sits around the source regardless of world projection.
            vec2 centre=pc.box.xy+pc.box.zw*0.5;
            float dpx=length(gl_FragCoord.xy-centre)/max(1.0,pc.box.z*0.5);
            float falloff=clamp(1.0-dpx,0.0,1.0);
            light=vec4(pc.colour.rgb*haze*falloff*falloff*pc.colour.w*0.25,0.0);
        }
        """;
}
