// SPDX-License-Identifier: BSD-2-Clause
using System;
using System.Runtime.InteropServices;
using Godot;
using RD = Godot.RenderingDevice;
using N2 = System.Numerics.Vector2;
using N3 = System.Numerics.Vector3;
using N4 = System.Numerics.Vector4;

namespace GUO.Renderer.SpeedMode.PhysicalWorld;

/// <summary>
/// Render-thread-only one-lamp pilot. Six perspective faces occupy one 3x2 D32
/// atlas and use one nearest sampler. Triangles preserve full Z intervals; no
/// nearest-wall/top reduction, CPU per-pixel query or cubemap allocation exists.
/// </summary>
internal sealed class StructuralLampDepthRd : IDisposable
{
    internal const int ParameterHeaderBytes = 80;
    // One stream position plus one art UV/cell word per vertex (std430 vec4s).
    private const int VertexBytes = 32;
    private RD _rd;
    private Rid _shader, _pipeline, _depth, _framebuffer, _vertices, _parameters, _set;
    private Rid _artMask, _artMaskSampler;
    private ulong _artMaskVersion;
    private uint _vertexCapacity, _parameterCapacity;
    private int _resolution, _vertexCount;
    private byte[] _vertexUpload = Array.Empty<byte>(), _parameterUpload = Array.Empty<byte>();
    private uint[] _known = Array.Empty<uint>();
    private PhysicalWorldSnapshot _uploaded, _covered;
    private PhysicalLampProjection _drawnProjection, _coveredProjection;
    private bool _hasDraw, _lastBypass;
    internal Rid DepthRid => Ready ? _depth : default;
    internal Rid ParametersRid => Ready ? _parameters : default;
    internal bool Ready { get; private set; }
    internal int KnownReceiverCellCount { get; private set; }
    internal int TriangleCount => _vertexCount / 3;
    internal int GeometryUploads { get; private set; }
    internal int DepthDraws { get; private set; }
    internal PhysicalSnapshotKey SnapshotKey { get; private set; }
    internal PhysicalLampProjection Projection { get; private set; }
#if DEBUG
    internal static bool ProbeBypass;
#endif

    internal void Render(RD device, PhysicalWorldSnapshot snapshot, in PhysicalLampProjection projection,
        ReadOnlySpan<byte> artMask = default, ulong artMaskVersion = 0)
    {
        Ready = false;
        ArgumentNullException.ThrowIfNull(snapshot);
        try
        {
            if (snapshot.Overflow || snapshot.Triangles.Length > PhysicalWorldBuilder.MaxTriangles)
                throw new InvalidOperationException("Structural lamp snapshot exceeds its bounded domain.");
            _rd ??= device ?? throw new NotSupportedException("Structural lamps require Depth World RenderingDevice.");
            if (_rd != device) throw new InvalidOperationException("Structural lamp device changed during a ticket.");
            EnsureResources(projection.FaceResolution);
            bool geometryChanged = !ReferenceEquals(_uploaded, snapshot);
            if (geometryChanged) UploadGeometry(snapshot);
            EnsureArtMask(artMask, artMaskVersion);
            bool coverageChanged = !ReferenceEquals(_covered, snapshot)
                || _coveredProjection.Lamp != projection.Lamp;
            if (coverageChanged)
            {
                int cells = checked(snapshot.Bounds.Width * snapshot.Bounds.Height);
                if (_known.Length < cells) _known = new uint[cells];
                KnownReceiverCellCount = projection.BuildKnownReceiverCells(snapshot, _known);
                _covered = snapshot; _coveredProjection = projection;
            }
            bool bypass = false;
#if DEBUG
            bypass = ProbeBypass;
#endif
            if (!_hasDraw || geometryChanged || coverageChanged || _drawnProjection != projection || bypass != _lastBypass)
                UploadParameters(snapshot, projection, bypass);
            EnsureSet();
            if (!_hasDraw || geometryChanged || _drawnProjection != projection)
            {
                DrawDepth(); _drawnProjection = projection; _hasDraw = true;
            }
            SnapshotKey = snapshot.Key; Projection = projection; Ready = true;
        }
        catch { Dispose(); throw; }
    }

    private void EnsureResources(int resolution)
    {
        if (!_shader.IsValid)
        {
            using var source = new RDShaderSource { Language = RD.ShaderLanguage.Glsl,
                SourceVertex = VertexGlsl, SourceFragment = FragmentGlsl };
            using var code = _rd.ShaderCompileSpirVFromSource(source);
            if (!string.IsNullOrEmpty(code.CompileErrorVertex) || !string.IsNullOrEmpty(code.CompileErrorFragment))
                throw new InvalidOperationException(code.CompileErrorVertex + code.CompileErrorFragment);
            _shader = _rd.ShaderCreateFromSpirV(code, "guo_structural_lamp_depth"); Require(_shader, "shader");
        }
        if (_depth.IsValid && _resolution == resolution) return;
        Free(ref _pipeline); Free(ref _framebuffer); Free(ref _depth); _hasDraw = false;
        var usage = RD.TextureUsageBits.DepthStencilAttachmentBit | RD.TextureUsageBits.SamplingBit | RD.TextureUsageBits.CanCopyFromBit;
        if (!_rd.TextureIsFormatSupportedForUsage(RD.DataFormat.D32Sfloat, usage))
            throw new NotSupportedException("Structural lamps require sampleable D32 depth.");
        using var format = new RDTextureFormat { Width = (uint)(resolution * 3), Height = (uint)(resolution * 2),
            Depth = 1, ArrayLayers = 1, Mipmaps = 1, TextureType = RD.TextureType.Type2D,
            Samples = RD.TextureSamples.Samples1, Format = RD.DataFormat.D32Sfloat, UsageBits = usage };
        using var view = new RDTextureView();
        _depth = _rd.TextureCreate(format, view); Require(_depth, "atlas");
        _framebuffer = _rd.FramebufferCreate(new Godot.Collections.Array<Rid> { _depth }); Require(_framebuffer, "framebuffer");
        using var raster = new RDPipelineRasterizationState { CullMode = RD.PolygonCullMode.Disabled };
        using var samples = new RDPipelineMultisampleState();
        using var depth = new RDPipelineDepthStencilState { EnableDepthTest = true, EnableDepthWrite = true,
            DepthCompareOperator = RD.CompareOperator.LessOrEqual };
        using var blend = new RDPipelineColorBlendState();
        _pipeline = _rd.RenderPipelineCreate(_shader, _rd.FramebufferGetFormat(_framebuffer), RD.InvalidId,
            RD.RenderPrimitive.Triangles, raster, samples, depth, blend); Require(_pipeline, "pipeline");
        if (!_rd.RenderPipelineIsValid(_pipeline)) throw new InvalidOperationException("Structural lamp pipeline is invalid.");
        _resolution = resolution;
    }

    private void UploadGeometry(PhysicalWorldSnapshot snapshot)
    {
        int count = 0;
        foreach (ref readonly PhysicalTriangle triangle in snapshot.Triangles.Span)
            if ((triangle.Material & PhysicalMaterial.BlocksLocalLight) != 0) count += 3;
        int bytes = checked(count * VertexBytes);
        EnsureBuffer(ref _vertices, ref _vertexCapacity, Math.Max(VertexBytes, bytes));
        if (_vertexUpload.Length < bytes) _vertexUpload = new byte[_vertexCapacity];
        Span<N4> vertices = MemoryMarshal.Cast<byte, N4>(_vertexUpload.AsSpan(0, bytes));
        int i = 0;
        foreach (ref readonly PhysicalTriangle triangle in snapshot.Triangles.Span)
        {
            if ((triangle.Material & PhysicalMaterial.BlocksLocalLight) == 0) continue;
            // PORT DEVIATION (GUO): art cell + native UV ride with the vertex so
            // the fragment can discard a window's transparent opening texel.
            Push(vertices, ref i, triangle.A, triangle.UvA, triangle.MaskCell);
            Push(vertices, ref i, triangle.B, triangle.UvB, triangle.MaskCell);
            Push(vertices, ref i, triangle.C, triangle.UvC, triangle.MaskCell);
        }
        if (bytes > 0 && _rd.BufferUpdate(_vertices, 0, (uint)bytes, _vertexUpload.AsSpan(0, bytes)) != Error.Ok)
            throw new InvalidOperationException("Structural lamp geometry upload failed.");
        _vertexCount = count; _uploaded = snapshot; GeometryUploads++;
    }

    private static void Push(Span<N4> vertices, ref int i, N3 position, N2 uv, int maskCell)
    {
        vertices[i++] = new N4(position, 1);
        vertices[i++] = new N4(uv.X, uv.Y, maskCell, 0);
    }

    // The published atlas is game-thread data; the render thread only uploads it
    // when its version moves. An empty span means "no window art in this frame".
    private void EnsureArtMask(ReadOnlySpan<byte> artMask, ulong version)
    {
        if (!_artMask.IsValid)
        {
            var usage = RD.TextureUsageBits.SamplingBit | RD.TextureUsageBits.CanUpdateBit;
            if (!_rd.TextureIsFormatSupportedForUsage(RD.DataFormat.R8Unorm, usage))
                throw new NotSupportedException("Structural lamps require a sampleable R8 window-art mask.");
            using var format = new RDTextureFormat
            {
                Width = (uint)ArtMaskAtlas.Size, Height = (uint)ArtMaskAtlas.Size, Depth = 1,
                ArrayLayers = 1, Mipmaps = 1, TextureType = RD.TextureType.Type2D,
                Samples = RD.TextureSamples.Samples1, Format = RD.DataFormat.R8Unorm, UsageBits = usage
            };
            using var view = new RDTextureView();
            _artMask = _rd.TextureCreate(format, view,
                new Godot.Collections.Array<byte[]> { artMask.IsEmpty ? OpaqueMask() : artMask.ToArray() });
            Require(_artMask, "window-art mask");
            using var sampler = new RDSamplerState
            {
                MagFilter = RD.SamplerFilter.Nearest, MinFilter = RD.SamplerFilter.Nearest,
                MipFilter = RD.SamplerFilter.Nearest,
                RepeatU = RD.SamplerRepeatMode.ClampToEdge, RepeatV = RD.SamplerRepeatMode.ClampToEdge,
                RepeatW = RD.SamplerRepeatMode.ClampToEdge, MinLod = 0, MaxLod = 0, EnableCompare = false,
            };
            _artMaskSampler = _rd.SamplerCreate(sampler); Require(_artMaskSampler, "window-art sampler");
            _artMaskVersion = artMask.IsEmpty ? 0 : version;
            return;
        }
        if (artMask.IsEmpty || version == _artMaskVersion) return;
        if (_rd.TextureUpdate(_artMask, 0, artMask.ToArray()) != Error.Ok)
            throw new InvalidOperationException("Structural lamp window-art mask update failed.");
        _artMaskVersion = version;
    }

    private static byte[] OpaqueMask()
    {
        var opaque = new byte[ArtMaskAtlas.Size * ArtMaskAtlas.Size];
        Array.Fill(opaque, (byte)255);
        return opaque;
    }

    private void UploadParameters(PhysicalWorldSnapshot snapshot, in PhysicalLampProjection p, bool bypass)
    {
        var b = snapshot.Bounds;
        int cells = checked(b.Width * b.Height), bytes = checked(ParameterHeaderBytes + cells * sizeof(uint));
        EnsureBuffer(ref _parameters, ref _parameterCapacity, bytes);
        if (_parameterUpload.Length < bytes) _parameterUpload = new byte[_parameterCapacity];
        Span<N4> header = MemoryMarshal.Cast<byte, N4>(_parameterUpload.AsSpan(0, ParameterHeaderBytes));
        header[0] = new(p.Lamp.Position.X - p.Origin.X, p.Lamp.Position.Y - p.Origin.Y, p.Lamp.Position.Z, p.Lamp.Radius);
        header[1] = new(p.FaceResolution, p.Near, p.Far, p.Tangent);
        header[2] = new(b.X - p.Origin.X, b.Y - p.Origin.Y, b.Right - p.Origin.X, b.Bottom - p.Origin.Y);
        header[3] = new(b.Width, b.Height, p.Bias / p.Far, bypass ? 0 : 1);
        header[4] = new(p.Origin.X, p.Origin.Y, p.OfferIndex, KnownReceiverCellCount);
        MemoryMarshal.AsBytes(_known.AsSpan(0, cells)).CopyTo(_parameterUpload.AsSpan(ParameterHeaderBytes));
        if (_rd.BufferUpdate(_parameters, 0, (uint)bytes, _parameterUpload.AsSpan(0, bytes)) != Error.Ok)
            throw new InvalidOperationException("Structural lamp parameter upload failed.");
        _lastBypass = bypass;
    }

    private void EnsureBuffer(ref Rid buffer, ref uint capacity, int bytes)
    {
        if (buffer.IsValid && capacity >= bytes) return;
        FreeSet(); Free(ref buffer);
        uint next = Math.Max(4096u, capacity);
        while (next < bytes) next = checked(next * 2);
        buffer = _rd.StorageBufferCreate(next, ReadOnlySpan<byte>.Empty, (RD.StorageBufferUsage)0, (RD.BufferCreationBits)0);
        Require(buffer, "buffer"); capacity = next;
    }

    private void EnsureSet()
    {
        if (_set.IsValid && _rd.UniformSetIsValid(_set)) return;
        using var vertices = new RDUniform { UniformType = RD.UniformType.StorageBuffer, Binding = 0 };
        using var parameters = new RDUniform { UniformType = RD.UniformType.StorageBuffer, Binding = 1 };
        using var artMask = new RDUniform { UniformType = RD.UniformType.SamplerWithTexture, Binding = 2 };
        vertices.AddId(_vertices); parameters.AddId(_parameters);
        artMask.AddId(_artMaskSampler); artMask.AddId(_artMask);
        _set = _rd.UniformSetCreate(new Godot.Collections.Array<RDUniform> { vertices, parameters, artMask }, _shader, 0);
        Require(_set, "set");
    }

    private void DrawDepth()
    {
        _rd.CaptureTimestamp("speed.structural-lamp.begin");
        long list = _rd.DrawListBegin(_framebuffer, RD.DrawFlags.ClearDepth, null, 1.0f);
        if (list == RD.InvalidId) throw new InvalidOperationException("Structural lamp draw list failed.");
        try
        {
            if (_vertexCount > 0)
            {
                _rd.DrawListBindRenderPipeline(list, _pipeline); _rd.DrawListBindUniformSet(list, _set, 0);
                _rd.DrawListDraw(list, false, 6, (uint)_vertexCount);
            }
        }
        finally { _rd.DrawListEnd(); }
        _rd.CaptureTimestamp("speed.structural-lamp.end"); DepthDraws++;
    }

    private static void Require(Rid rid, string name) { if (!rid.IsValid) throw new InvalidOperationException("Could not create structural lamp " + name + "."); }
    private void Free(ref Rid rid) { if (rid.IsValid) _rd.FreeRid(rid); rid = default; }
    private void FreeSet() { if (_set.IsValid && _rd.UniformSetIsValid(_set)) _rd.FreeRid(_set); _set = default; }
    public void Dispose()
    {
        Ready = false; SnapshotKey = default;
        if (_rd != null)
        {
            FreeSet(); Free(ref _pipeline); Free(ref _framebuffer); Free(ref _depth);
            Free(ref _vertices); Free(ref _parameters); Free(ref _shader);
            Free(ref _artMask); Free(ref _artMaskSampler);
        }
        _rd = null; _resolution = _vertexCount = 0; _vertexCapacity = _parameterCapacity = 0;
        _artMaskVersion = 0;
        _uploaded = _covered = null; _hasDraw = false; KnownReceiverCellCount = 0;
        _known = Array.Empty<uint>(); _vertexUpload = _parameterUpload = Array.Empty<byte>();
    }

    private const string BasisGlsl = """
        const vec3 forward_axes[6]=vec3[6](vec3(1,0,0),vec3(-1,0,0),vec3(0,1,0),vec3(0,-1,0),vec3(0,0,1),vec3(0,0,-1));
        const vec3 right_axes[6]=vec3[6](vec3(0,-1,0),vec3(0,1,0),vec3(1,0,0),vec3(-1,0,0),vec3(1,0,0),vec3(1,0,0));
        const vec3 up_axes[6]=vec3[6](vec3(0,0,1),vec3(0,0,1),vec3(0,0,1),vec3(0,0,1),vec3(0,-1,0),vec3(0,1,0));
        """;
    private const string ParameterGlsl = """
        layout(set=0,binding=1,std430) readonly buffer Parameters {
            vec4 lamp; vec4 info; vec4 bounds; vec4 domain; vec4 origin; uint known[];
        } physical_lamp;
        """;
    private const string VertexGlsl = "#version 450\n" + BasisGlsl + "\n" + ParameterGlsl + "\n" + """
        layout(set=0,binding=0,std430) readonly buffer Vertices { vec4 vertices[]; };
        layout(location=0) flat out int face;
        layout(location=1) out vec3 metric_position;
        layout(location=2) flat out int art_cell;
        layout(location=3) out vec2 art_uv;
        void main() {
            face=gl_InstanceIndex;
            vec4 pv=vertices[gl_VertexIndex*2];
            vec4 au=vertices[gl_VertexIndex*2+1];
            art_cell=int(au.z+0.5);
            art_uv=au.xy;
            vec3 p=pv.xyz;
            p.xy-=physical_lamp.origin.xy;
            p-=physical_lamp.lamp.xyz; p.z*=0.12856487;
            metric_position=p;
            float major=dot(forward_axes[face],p),near_z=physical_lamp.info.y,far_z=physical_lamp.info.z;
            vec2 clip=vec2(dot(right_axes[face],p),dot(up_axes[face],p))/physical_lamp.info.w;
            vec2 offset=(vec2(face%3,face/3)*2.0+1.0)/vec2(3,2)-1.0;
            gl_Position=vec4(clip/vec2(3,2)+major*offset,
                far_z/(far_z-near_z)*major-near_z*far_z/(far_z-near_z),major);
        }
        """;
    private const string FragmentGlsl = "#version 450\n" + BasisGlsl + "\n" + ParameterGlsl + "\n" + """
        layout(set=0,binding=2) uniform sampler2D art_mask;
        layout(location=0) flat in int face;
        layout(location=1) in vec3 metric_position;
        layout(location=2) flat in int art_cell;
        layout(location=3) in vec2 art_uv;
        void main() {
            // Each instance owns one atlas rectangle. Hardware clips near/far;
            // this exact rectangle clip prevents a wide triangle spilling into another face.
            vec2 low=vec2(face%3,face/3)*physical_lamp.info.x;
            if(any(lessThan(gl_FragCoord.xy,low)) || any(greaterThanEqual(gl_FragCoord.xy,low+physical_lamp.info.x))) discard;
            // PORT DEVIATION (GUO): a window/door face carries its native art cell.
            // A transparent native texel is a real opening: discard it so the depth
            // raster holds the aperture exactly, and light crosses only that hole.
            if(art_cell>=0) {
                vec2 uv=clamp(art_uv,vec2(0.0),vec2(0.999));
                vec2 atlas=(vec2(float(art_cell%16),float(art_cell/16))+uv)*0.0625;
                if(textureLod(art_mask,atlas,0.0).r<0.5) discard;
            }
            gl_FragDepth=clamp(dot(forward_axes[face],metric_position)/physical_lamp.info.z,0.0,1.0);
        }
        """;

    // Copy/adapt these bindings in the existing light shader. Caller passes native
    // origin-relative XYZ, qualification bit and CURRENT offer index. Only Clear
    // or Blocked replace old reach/polar; Unknown preserves existing behavior.
    internal const string SamplingGlsl = """
        // Required: sampler2D structural_lamp_depth; SSBO physical_lamp with
        // vec4 lamp,info,bounds,domain,origin; uint known[] (80-byte header).
        // -1 unknown, 0 complete clear segment, 1 qualified opaque hit.
        int structural_lamp_status(vec3 position,int packed,int offer) {
            if((packed&256)==0 || physical_lamp.domain.w<0.5 || offer!=int(physical_lamp.origin.z+0.5)
                || any(isnan(position)) || any(isinf(position))) return -1;
            if(any(lessThan(position.xy,physical_lamp.bounds.xy)) || any(greaterThanEqual(position.xy,physical_lamp.bounds.zw))) return -1;
            // PORT DEVIATION (GUO): the light's own local pool is never blocked
            // by a structure above it. Under a doorframe/arch/bridge a caster
            // above the lamp would otherwise mark the whole pool blocked and
            // switch the carried light off until you step fully inside; the
            // reach map already handles this local area.
            if(length(position.xy-physical_lamp.lamp.xy)<2.0) return -1;
            vec3 p=position-physical_lamp.lamp.xyz; p.z*=0.12856487;
            vec3 a=abs(p);
            int face=a.x>=a.y && a.x>=a.z ? (p.x>=0.0 ? 0:1) : a.y>=a.z ? (p.y>=0.0 ? 2:3) : (p.z>=0.0 ? 4:5);
            float major=max(a.x,max(a.y,a.z));
            if(major<physical_lamp.info.y || major>=physical_lamp.info.z) return -1;
            vec2 side=face==0 ? vec2(-p.y,p.z) : face==1 ? vec2(p.y,p.z) : face==2 ? vec2(p.x,p.z)
                : face==3 ? vec2(-p.x,p.z) : face==4 ? vec2(p.x,-p.y) : vec2(p.x,p.y);
            vec2 uv=side/(major*physical_lamp.info.w)*0.5+0.5;
            float inset=0.5/physical_lamp.info.x;
            uv=(vec2(face%3,face/3)+clamp(uv,vec2(inset),vec2(1.0-inset)))/vec2(3,2);
            float blocker=textureLod(structural_lamp_depth,uv,0.0).r;
            if(blocker<major/physical_lamp.info.z-physical_lamp.domain.z) return 1;
            ivec2 cell=ivec2(floor(position.xy-physical_lamp.bounds.xy));
            uint known=physical_lamp.known[cell.y*int(physical_lamp.domain.x)+cell.x];
            return known!=0u ? 0 : -1;
        }
        """;
}
