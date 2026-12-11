// SPDX-License-Identifier: BSD-2-Clause
// GUO-owned: additive light rays for lamps. The current light target is copied,
// then every pixel scatters it toward each lamp's screen centre with a radial
// kernel. Because the source is the already-shadowed light buffer, a beam only
// exists where the lamp actually lights something, so walls cut it naturally.
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Godot;
using RD = Godot.RenderingDevice;

namespace GUO.Renderer.SpeedMode.PhysicalWorld;

internal sealed class LampRayPassRd : IDisposable
{
    /// <summary>One lamp: its screen centre, radius and per-lamp strength.</summary>
    internal readonly record struct Ray(Vector2 Centre, float Radius, float Strength);

    internal const int MaxLamps = 8;
    private RD _rd;
    private Rid _shader, _pipeline, _sampler, _copy, _copySet, _lamps, _lampsSet;
    private Rid _boundLight;
    private long _format = -1;
    private Vector2I _size;
    private readonly byte[] _push = new byte[32];
    private byte[] _lampUpload = Array.Empty<byte>();
    private int _lampCount;
    private float _strength;

    internal bool Ready { get; private set; }
    internal string Failure { get; private set; }

    internal bool Draw(RD rd, Rid framebuffer, Rid light, Vector2I size,
        ReadOnlySpan<Ray> rays, float strength)
    {
        Ready = false;
        if (strength <= 0.001f || rays.Length == 0 || !light.IsValid || size.X <= 0 || size.Y <= 0) return false;
        try
        {
            _rd = rd ?? throw new NotSupportedException("Lamp rays need the light RenderingDevice.");
            Ensure(framebuffer, size);
            if (!_rd.TextureIsValid(light)) return false;
            Copy(light, size);
            UploadLamps(rays);
            EnsureSets();
            _lampCount = Math.Min(rays.Length, MaxLamps);
            _strength = strength;
            long list = _rd.DrawListBegin(framebuffer, (RD.DrawFlags)0, null, 1.0f);
            if (list == RD.InvalidId) throw new InvalidOperationException("lamp ray draw list failed.");
            try
            {
                WritePush(size);
                _rd.DrawListBindRenderPipeline(list, _pipeline);
                _rd.DrawListSetPushConstant(list, _push, (uint)_push.Length);
                _rd.DrawListBindUniformSet(list, _copySet, 0);
                _rd.DrawListDraw(list, false, 1, 6);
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

    private void Copy(Rid light, Vector2I size)
    {
        if (!_copy.IsValid) return;
        _rd.TextureCopy(light, _copy, Vector3.Zero, Vector3.Zero, new Vector3(size.X, size.Y, 1), 0, 0, 0, 0);
    }

    private void UploadLamps(ReadOnlySpan<Ray> rays)
    {
        int count = Math.Min(rays.Length, MaxLamps);
        int bytes = MaxLamps * 16;
        if (_lampUpload.Length < bytes) _lampUpload = new byte[bytes];
        Span<Vector4> data = MemoryMarshal.Cast<byte, Vector4>(_lampUpload.AsSpan(0, bytes));
        for (int i = 0; i < MaxLamps; i++)
        {
            data[i] = i < count
                ? new Vector4(rays[i].Centre.X, rays[i].Centre.Y, Math.Max(1f, rays[i].Radius), Math.Clamp(rays[i].Strength, 0f, 2f))
                : Vector4.Zero;
        }
        EnsureBuffer(ref _lamps, bytes);
        _rd.BufferUpdate(_lamps, 0, (uint)bytes, _lampUpload.AsSpan(0, bytes));
    }

    private void WritePush(Vector2I size)
    {
        Span<Vector4> block = MemoryMarshal.Cast<byte, Vector4>(_push.AsSpan());
        block[0] = new Vector4(size.X, size.Y, 0, 0);
        block[1] = new Vector4(_lampCount, _strength, 0, 0);
    }

    private void Ensure(Rid framebuffer, Vector2I size)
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
            using var sampler = new RDSamplerState { MagFilter = RD.SamplerFilter.Linear,
                MinFilter = RD.SamplerFilter.Linear, MipFilter = RD.SamplerFilter.Nearest,
                RepeatU = RD.SamplerRepeatMode.ClampToEdge, RepeatV = RD.SamplerRepeatMode.ClampToEdge, MaxLod = 0 };
            _sampler = _rd.SamplerCreate(sampler);
            Require(_sampler, "lamp ray sampler");
        }
        long format = _rd.FramebufferGetFormat(framebuffer);
        bool recreate = !_copy.IsValid || _size != size || _format != format;
        if (recreate)
        {
            FreeSets();
            Free(ref _copy);
            using var spec = new RDTextureFormat { Width = (uint)size.X, Height = (uint)size.Y, Depth = 1,
                ArrayLayers = 1, Mipmaps = 1, TextureType = RD.TextureType.Type2D,
                Samples = RD.TextureSamples.Samples1, Format = (RD.DataFormat)format,
                UsageBits = RD.TextureUsageBits.SamplingBit | RD.TextureUsageBits.CanCopyToBit | RD.TextureUsageBits.CanUpdateBit };
            using var view = new RDTextureView();
            _copy = _rd.TextureCreate(spec, view);
            Require(_copy, "lamp ray light copy");
            _size = size; _format = format; _boundLight = default;
            EnsureBuffer(ref _lamps, MaxLamps * 16);
        }
        if (_pipeline.IsValid && _format == format) return;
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
    }

    private void EnsureSets()
    {
        if (!_copySet.IsValid || _rd.UniformSetIsValid(_copySet) == false)
        {
            using var copy = new RDUniform { UniformType = RD.UniformType.SamplerWithTexture, Binding = 0 };
            copy.AddId(_sampler); copy.AddId(_copy);
            using var lamps = new RDUniform { UniformType = RD.UniformType.StorageBuffer, Binding = 1 };
            lamps.AddId(_lamps);
            _copySet = _rd.UniformSetCreate(new Godot.Collections.Array<RDUniform> { copy, lamps }, _shader, 0);
            Require(_copySet, "lamp ray set");
        }
    }

    private void EnsureBuffer(ref Rid buffer, int bytes)
    {
        if (buffer.IsValid) return;
        buffer = _rd.StorageBufferCreate((uint)Math.Max(128, bytes), ReadOnlySpan<byte>.Empty,
            (RD.StorageBufferUsage)0, (RD.BufferCreationBits)0);
        Require(buffer, "lamp ray buffer");
    }

    private static void Require(Rid rid, string name)
    { if (!rid.IsValid) throw new InvalidOperationException("Could not create " + name + "."); }
    private void Free(ref Rid rid) { if (rid.IsValid) _rd?.FreeRid(rid); rid = default; }
    private void FreeSets()
    {
        if (_copySet.IsValid && _rd.UniformSetIsValid(_copySet)) _rd.FreeRid(_copySet);
        _copySet = default;
    }

    public void Dispose()
    {
        Ready = false;
        if (_rd != null)
        {
            FreeSets();
            Free(ref _pipeline); Free(ref _sampler); Free(ref _shader);
            Free(ref _copy); Free(ref _lamps);
        }
        _size = default; _format = -1; _lampCount = 0; _boundLight = default;
    }

    private const string VertexGlsl = """
        #version 450
        layout(push_constant,std430) uniform Frame { vec4 screen; vec4 misc; } pc;
        void main() {
            const vec2 c[6] = vec2[](vec2(-1,-1),vec2(1,-1),vec2(-1,1),vec2(-1,1),vec2(1,-1),vec2(1,1));
            gl_Position = vec4(c[gl_VertexIndex], 0.0, 1.0);
        }
        """;

    private const string FragmentGlsl = """
        #version 450
        layout(set=0,binding=0) uniform sampler2D lit_copy;
        layout(set=0,binding=1,std430) readonly buffer Lamps { vec4 lamps[]; };
        layout(push_constant,std430) uniform Frame { vec4 screen; vec4 misc; } pc;
        layout(location=0) out vec4 light;
        void main() {
            int count = int(pc.misc.x);
            float strength = pc.misc.y;
            vec2 pixel = gl_FragCoord.xy;
            vec2 uv = pixel / pc.screen.xy;
            vec3 acc = vec3(0.0);
            for (int i = 0; i < 8; i++) {
                if (i >= count) break;
                vec4 lamp = lamps[i];
                float radius = lamp.z;
                if (radius <= 0.0) continue;
                vec2 centre = lamp.xy;
                vec2 delta = centre - pixel;
                float d = length(delta);
                float mask = clamp(1.0 - d / radius, 0.0, 1.0);
                if (mask <= 0.0) continue;
                // 10 taps from the pixel toward the lamp, scattered back out.
                vec3 sum = vec3(0.0);
                for (int k = 1; k <= 10; k++) {
                    vec2 p = pixel + delta * (float(k) / 11.0);
                    sum += texture(lit_copy, p / pc.screen.xy).rgb;
                }
                acc += sum * (1.0 / 10.0) * mask * mask * lamp.w;
            }
            light = vec4(acc * strength * 0.35, 0.0);
        }
        """;
}
