// SPDX-License-Identifier: BSD-2-Clause
// GUO-owned: bounded native structure depth for optional enhanced sunlight.
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Godot;
using GUO.Renderer.SpeedMode.Shadows;
using N2 = System.Numerics.Vector2;
using N3 = System.Numerics.Vector3;
using N4 = System.Numerics.Vector4;
using RD = Godot.RenderingDevice;

namespace GUO.Renderer.SpeedMode.PhysicalWorld;

/// <summary>
/// Render-thread-owned depth map. Render consumes an immutable admitted-ticket
/// snapshot; callers bind DepthRid and ParametersRid only after Ready is true.
/// A failure throws through the existing whole-light-frame classic fallback.
/// No worker, readback, presentation geometry or scene mutation is used here.
/// </summary>
internal sealed class StructuralSunDepthRd : IDisposable
{
    internal const int ParameterHeaderBytes = 128;
    // One stream position plus one art UV/cell word per vertex (std430 vec4s).
    private const int VertexBytes = 32;
    private RD _rd;
    private Rid _shader, _pipeline, _depth, _framebuffer, _vertices, _parameters, _set;
    private Rid _artMask, _artMaskSampler;
    private ulong _artMaskVersion;
    // PORT DEVIATION (GUO): sprite casters (mobiles/trees) draw as real cards.
    private Rid _spriteSampler, _whiteSprite, _whiteSpriteSet;
    private readonly Dictionary<Rid, Rid> _spriteSets = new();
    private Rid[] _casterTextures = Array.Empty<Rid>();
    private int _snapshotVertices, _casterCount, _lastCasterCount;
    private uint _vertexCapacity, _parameterCapacity;
    private int _resolution, _vertexCount;
    private byte[] _vertexUpload = Array.Empty<byte>(), _parameterUpload = Array.Empty<byte>();
    private uint[] _known = Array.Empty<uint>();
    private PhysicalWorldSnapshot _uploadedSnapshot, _coveredSnapshot;
    private PhysicalSunProjection _drawnProjection, _coveredProjection;
    private bool _hasDraw, _uploadedBypass;

    internal Rid DepthRid => Ready ? _depth : default;
    internal Rid ParametersRid => Ready ? _parameters : default;
    internal bool Ready { get; private set; }
    internal int KnownReceiverCellCount { get; private set; }
    internal int UnknownReceiverCellCount { get; private set; }
    internal int GeometryUploads { get; private set; }
    internal int DepthDraws { get; private set; }
    internal int TriangleCount => _vertexCount / 3;
    internal PhysicalSnapshotKey SnapshotKey { get; private set; }
    internal PhysicalSunProjection Projection { get; private set; }
#if DEBUG
    // Source-isolation fixture: preserve every resource and pass, suppress only
    // the structural contribution. Never a runtime/player-facing option.
    internal static bool ProbeBypass;
#endif

    internal void Render(RD device, PhysicalWorldSnapshot snapshot, in PhysicalSunProjection projection,
        ReadOnlySpan<byte> artMask = default, ulong artMaskVersion = 0,
        ReadOnlySpan<SpriteCaster> casters = default)
    {
        Ready = false;
        ArgumentNullException.ThrowIfNull(snapshot);
        try
        {
            if (snapshot.Overflow || snapshot.Triangles.Length > PhysicalWorldBuilder.MaxTriangles)
                throw new InvalidOperationException("Physical sun snapshot exceeds its structural domain.");
            _rd ??= device ?? throw new NotSupportedException("Structural sun requires the Depth World RenderingDevice.");
            if (_rd != device) throw new InvalidOperationException("Structural sun device changed during a ticket.");
            EnsureResources(projection.Resolution);
            bool geometryChanged = !ReferenceEquals(_uploadedSnapshot, snapshot);
            bool coverageChanged = !ReferenceEquals(_coveredSnapshot, snapshot)
                || _coveredProjection.SourceToSun != projection.SourceToSun
                || _coveredProjection.ReceiverMinZ != projection.ReceiverMinZ
                || _coveredProjection.CasterCeiling != projection.CasterCeiling;
            if (geometryChanged) UploadGeometry(snapshot);
            EnsureArtMask(artMask, artMaskVersion);
            UploadCasters(projection, casters);
            if (coverageChanged)
            {
                int cells = checked(snapshot.Bounds.Width * snapshot.Bounds.Height);
                if (_known.Length < cells) _known = new uint[cells];
                KnownReceiverCellCount = projection.BuildKnownReceiverCells(snapshot, _known);
                UnknownReceiverCellCount = cells - KnownReceiverCellCount;
                _coveredSnapshot = snapshot; _coveredProjection = projection;
            }
            bool bypass = false;
#if DEBUG
            bypass = ProbeBypass;
#endif
            bool parametersChanged = !_hasDraw || geometryChanged || coverageChanged
                || _drawnProjection != projection || bypass != _uploadedBypass;
            if (parametersChanged) UploadParameters(snapshot, projection, bypass);
            EnsureSet();
            EnsureSpriteSets();
            bool redraw = !_hasDraw || geometryChanged || _drawnProjection != projection
                || _casterCount > 0 || _lastCasterCount > 0;
            if (redraw)
            {
                DrawDepth();
                _drawnProjection = projection; _hasDraw = true;
            }
            _lastCasterCount = _casterCount;
            SnapshotKey = snapshot.Key; Projection = projection;
            Ready = true;
        }
        catch
        {
            Dispose();
            throw;
        }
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
            _shader = _rd.ShaderCreateFromSpirV(code, "guo_structural_sun_depth");
            Require(_shader, "shader");
        }
        if (_depth.IsValid && _resolution == resolution) return;
        Free(ref _pipeline); Free(ref _framebuffer); Free(ref _depth);
        _hasDraw = false;
        var usage = RD.TextureUsageBits.DepthStencilAttachmentBit | RD.TextureUsageBits.SamplingBit
            | RD.TextureUsageBits.CanCopyFromBit;
        if (!_rd.TextureIsFormatSupportedForUsage(RD.DataFormat.D32Sfloat, usage))
            throw new NotSupportedException("Structural sun requires a sampleable D32 depth attachment.");
        using var format = new RDTextureFormat { Width = (uint)resolution, Height = (uint)resolution,
            Depth = 1, ArrayLayers = 1, Mipmaps = 1, TextureType = RD.TextureType.Type2D,
            Samples = RD.TextureSamples.Samples1, Format = RD.DataFormat.D32Sfloat, UsageBits = usage };
        using var view = new RDTextureView();
        _depth = _rd.TextureCreate(format, view); Require(_depth, "depth texture");
        _framebuffer = _rd.FramebufferCreate(new Godot.Collections.Array<Rid> { _depth });
        Require(_framebuffer, "framebuffer");
        using var raster = new RDPipelineRasterizationState { CullMode = RD.PolygonCullMode.Disabled };
        using var samples = new RDPipelineMultisampleState();
        using var depth = new RDPipelineDepthStencilState { EnableDepthTest = true, EnableDepthWrite = true,
            DepthCompareOperator = RD.CompareOperator.LessOrEqual };
        using var blend = new RDPipelineColorBlendState();
        _pipeline = _rd.RenderPipelineCreate(_shader, _rd.FramebufferGetFormat(_framebuffer), RD.InvalidId,
            RD.RenderPrimitive.Triangles, raster, samples, depth, blend);
        Require(_pipeline, "pipeline");
        if (!_rd.RenderPipelineIsValid(_pipeline)) throw new InvalidOperationException("Structural sun pipeline is invalid.");
        _resolution = resolution;
    }

    private void UploadGeometry(PhysicalWorldSnapshot snapshot)
    {
        ReadOnlySpan<PhysicalTriangle> triangles = snapshot.Triangles.Span;
        int count = 0;
        foreach (ref readonly PhysicalTriangle triangle in triangles)
            if ((triangle.Material & PhysicalMaterial.BlocksSun) != 0) count += 3;
        int byteCount = checked(count * VertexBytes);
        EnsureBuffer(ref _vertices, ref _vertexCapacity, Math.Max(VertexBytes, byteCount));
        if (_vertexUpload.Length < byteCount) _vertexUpload = new byte[_vertexCapacity];
        Span<N4> vertices = MemoryMarshal.Cast<byte, N4>(_vertexUpload.AsSpan(0, byteCount));
        int index = 0;
        foreach (ref readonly PhysicalTriangle triangle in triangles)
        {
            if ((triangle.Material & PhysicalMaterial.BlocksSun) == 0) continue;
            // PORT DEVIATION (GUO): art cell + native UV ride with the vertex so
            // the sun depth raster holds a window's opening, pixel for pixel.
            Push(vertices, ref index, triangle.A, triangle.UvA, triangle.MaskCell);
            Push(vertices, ref index, triangle.B, triangle.UvB, triangle.MaskCell);
            Push(vertices, ref index, triangle.C, triangle.UvC, triangle.MaskCell);
        }
        if (byteCount != 0 && _rd.BufferUpdate(_vertices, 0, (uint)byteCount, _vertexUpload.AsSpan(0, byteCount)) != Error.Ok)
            throw new InvalidOperationException("Structural sun geometry upload failed.");
        _vertexCount = count; _snapshotVertices = count; _uploadedSnapshot = snapshot; GeometryUploads++;
    }

    // Sprite cards are billboarded toward the sun so the silhouette that blocks
    // daylight is the native art, not a projected 2D mask.
    private void UploadCasters(in PhysicalSunProjection p, ReadOnlySpan<SpriteCaster> casters)
    {
        int count = 0;
        for (int i = 0; i < casters.Length; i++) if (casters[i].Usable) count++;
        _casterCount = count;
        if (count == 0) return;
        if (_casterTextures.Length < casters.Length) _casterTextures = new Rid[casters.Length];
        int needBytes = checked((_snapshotVertices + count * 6) * VertexBytes);
        if (_vertexCapacity < needBytes)
        {
            EnsureBuffer(ref _vertices, ref _vertexCapacity, needBytes);
            if (_uploadedSnapshot != null) { int uploads = GeometryUploads; UploadGeometry(_uploadedSnapshot); GeometryUploads = uploads; }
        }
        Span<N4> v = MemoryMarshal.Cast<byte, N4>(_vertexUpload.AsSpan(0, needBytes));
        float dx = p.SourceToSun.X, dy = p.SourceToSun.Y, len = MathF.Sqrt(dx * dx + dy * dy);
        if (len < 1e-4f) { dx = 1; dy = 0; } else { dx /= len; dy /= len; }
        int index = _snapshotVertices * 2, slot = 0;
        foreach (ref readonly SpriteCaster caster in casters)
        {
            if (!caster.Usable) continue;
            Card(v, ref index, caster, dx, dy);
            _casterTextures[slot++] = caster.RdRid;
        }
        int cardBytes = count * 6 * VertexBytes;
        if (_rd.BufferUpdate(_vertices, (uint)(_snapshotVertices * VertexBytes), (uint)cardBytes,
                _vertexUpload.AsSpan(_snapshotVertices * VertexBytes, cardBytes)) != Error.Ok)
            throw new InvalidOperationException("Structural sun sprite caster upload failed.");
    }

    private static void Card(Span<N4> v, ref int i, in SpriteCaster c, float dx, float dy)
    {
        N3 f = c.Foot;
        float rx = -dy * c.Width * 0.5f, ry = dx * c.Width * 0.5f;
        N3 bl = new(f.X - rx, f.Y - ry, f.Z), br = new(f.X + rx, f.Y + ry, f.Z);
        N3 tl = new(bl.X, bl.Y, f.Z + c.Height), tr = new(br.X, br.Y, f.Z + c.Height);
        Vector2 uvTr = c.V + c.W - c.U;
        PushCard(v, ref i, bl, c.U); PushCard(v, ref i, br, c.V); PushCard(v, ref i, tl, c.W);
        PushCard(v, ref i, br, c.V); PushCard(v, ref i, tr, uvTr); PushCard(v, ref i, tl, c.W);
    }

    private static void PushCard(Span<N4> v, ref int i, N3 position, Vector2 uv)
    {
        v[i++] = new N4(position, 1);
        // Cell -2 selects the sprite texture's own alpha in the fragment shader.
        v[i++] = new N4(uv.X, uv.Y, -2, 0);
    }

    private void EnsureSpriteSets()
    {
        if (_spriteSampler.IsValid) return;
        using var sampler = new RDSamplerState
        {
            MagFilter = RD.SamplerFilter.Nearest, MinFilter = RD.SamplerFilter.Nearest,
            MipFilter = RD.SamplerFilter.Nearest,
            RepeatU = RD.SamplerRepeatMode.ClampToEdge, RepeatV = RD.SamplerRepeatMode.ClampToEdge,
            RepeatW = RD.SamplerRepeatMode.ClampToEdge, MinLod = 0, MaxLod = 0, EnableCompare = false,
        };
        _spriteSampler = _rd.SamplerCreate(sampler); Require(_spriteSampler, "sprite sampler");
        using var format = new RDTextureFormat
        {
            Width = 1, Height = 1, Depth = 1, ArrayLayers = 1, Mipmaps = 1,
            TextureType = RD.TextureType.Type2D, Samples = RD.TextureSamples.Samples1,
            Format = RD.DataFormat.R8G8B8A8Unorm,
            UsageBits = RD.TextureUsageBits.SamplingBit | RD.TextureUsageBits.CanUpdateBit,
        };
        using var view = new RDTextureView();
        _whiteSprite = _rd.TextureCreate(format, view,
            new Godot.Collections.Array<byte[]> { new byte[] { 255, 255, 255, 255 } });
        Require(_whiteSprite, "white sprite");
        _whiteSpriteSet = SpriteSet(_whiteSprite);
    }

    private Rid SpriteSet(Rid texture)
    {
        // A few native draws carry a texture wrapper with no RD texture of its own;
        // binding one makes the set creation fail and the whole light ticket with
        // it. Skip that card rather than break every shadow.
        if (!_rd.TextureIsValid(texture)) return default;
        if (_spriteSets.TryGetValue(texture, out Rid set) && _rd.UniformSetIsValid(set)) return set;
        using var uniform = new RDUniform { UniformType = RD.UniformType.SamplerWithTexture, Binding = 0 };
        uniform.AddId(_spriteSampler); uniform.AddId(texture);
        set = _rd.UniformSetCreate(new Godot.Collections.Array<RDUniform> { uniform }, _shader, 1);
        Require(set, "sprite set");
        _spriteSets[texture] = set;
        return set;
    }

    private static void Push(Span<N4> vertices, ref int index, N3 position, N2 uv, int maskCell)
    {
        vertices[index++] = new N4(position, 1);
        vertices[index++] = new N4(uv.X, uv.Y, maskCell, 0);
    }

    // The published atlas is game-thread data; the render thread only uploads it
    // when its version moves. An empty span means "no window art in this frame".
    private void EnsureArtMask(ReadOnlySpan<byte> artMask, ulong version)
    {
        if (!_artMask.IsValid)
        {
            var usage = RD.TextureUsageBits.SamplingBit | RD.TextureUsageBits.CanUpdateBit;
            if (!_rd.TextureIsFormatSupportedForUsage(RD.DataFormat.R8Unorm, usage))
                throw new NotSupportedException("Structural sun requires a sampleable R8 window-art mask.");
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
            throw new InvalidOperationException("Structural sun window-art mask update failed.");
        _artMaskVersion = version;
    }

    private static byte[] OpaqueMask()
    {
        var opaque = new byte[ArtMaskAtlas.Size * ArtMaskAtlas.Size];
        Array.Fill(opaque, (byte)255);
        return opaque;
    }

    private void UploadParameters(PhysicalWorldSnapshot snapshot, in PhysicalSunProjection p, bool bypass)
    {
        PhysicalRect bounds = snapshot.Bounds;
        int cells = checked(bounds.Width * bounds.Height);
        int bytes = checked(ParameterHeaderBytes + cells * sizeof(uint));
        EnsureBuffer(ref _parameters, ref _parameterCapacity, bytes);
        if (_parameterUpload.Length < bytes) _parameterUpload = new byte[_parameterCapacity];
        Span<N4> header = MemoryMarshal.Cast<byte, N4>(_parameterUpload.AsSpan(0, ParameterHeaderBytes));
        header[0] = p.U; header[1] = p.V; header[2] = p.Depth;
        header[3] = new(bounds.X - p.Origin.X, bounds.Y - p.Origin.Y,
            bounds.Right - p.Origin.X, bounds.Bottom - p.Origin.Y);
        header[4] = new(bounds.Width, bounds.Height, 1f / p.Resolution, p.DepthBias);
        header[5] = new(p.SourceToSun.X / p.SourceToSun.Z, p.SourceToSun.Y / p.SourceToSun.Z,
            p.CasterCeiling, bypass ? 0 : p.Strength);
        header[6] = new(p.ReceiverMinZ, p.CasterCeiling, 1, KnownReceiverCellCount);
        header[7] = new(p.Origin.X, p.Origin.Y, 0, 0);
        MemoryMarshal.AsBytes(_known.AsSpan(0, cells)).CopyTo(_parameterUpload.AsSpan(ParameterHeaderBytes));
        if (_rd.BufferUpdate(_parameters, 0, (uint)bytes, _parameterUpload.AsSpan(0, bytes)) != Error.Ok)
            throw new InvalidOperationException("Structural sun parameters upload failed.");
        _uploadedBypass = bypass;
    }

    private void EnsureBuffer(ref Rid buffer, ref uint capacity, int bytes)
    {
        if (buffer.IsValid && capacity >= bytes) return;
        FreeSet(); Free(ref buffer);
        uint next = Math.Max(4096u, capacity);
        while (next < bytes) next = checked(next * 2);
        buffer = _rd.StorageBufferCreate(next, ReadOnlySpan<byte>.Empty, (RD.StorageBufferUsage)0, (RD.BufferCreationBits)0);
        Require(buffer, "storage buffer"); capacity = next;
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
        Require(_set, "uniform set");
    }

    private readonly byte[] _pushBase = new byte[4];

    private void PushBase(long list, int baseIndex)
    {
        System.BitConverter.TryWriteBytes(_pushBase, (uint)baseIndex);
        _rd.DrawListSetPushConstant(list, _pushBase, 4);
    }

    private void DrawDepth()
    {
        _rd.CaptureTimestamp("speed.structural-sun.begin");
        long list = _rd.DrawListBegin(_framebuffer, RD.DrawFlags.ClearDepth, null, 1.0f);
        if (list == RD.InvalidId) throw new InvalidOperationException("Structural sun draw list failed.");
        try
        {
            _rd.DrawListBindRenderPipeline(list, _pipeline);
            _rd.DrawListBindUniformSet(list, _set, 0);
            PushBase(list, 0);
            if (_vertexCount != 0)
            {
                _rd.DrawListBindUniformSet(list, _whiteSpriteSet, 1);
                _rd.DrawListDraw(list, false, 1, (uint)_vertexCount);
            }
            for (int c = 0; c < _casterCount; c++)
            {
                Rid set = SpriteSet(_casterTextures[c]);
                if (!set.IsValid) continue;
                _rd.DrawListBindUniformSet(list, set, 1);
                PushBase(list, _snapshotVertices + c * 6);
                _rd.DrawListDraw(list, false, 6, 1);
            }
        }
        finally { _rd.DrawListEnd(); }
        _rd.CaptureTimestamp("speed.structural-sun.end");
        DepthDraws++;
    }

    private static void Require(Rid rid, string name)
    {
        if (!rid.IsValid) throw new InvalidOperationException("Could not create structural sun " + name + ".");
    }
    private void FreeSet()
    {
        if (_set.IsValid && _rd.UniformSetIsValid(_set)) _rd.FreeRid(_set);
        _set = default;
    }
    private void Free(ref Rid rid) { if (rid.IsValid) _rd.FreeRid(rid); rid = default; }

    public void Dispose()
    {
        Ready = false; SnapshotKey = default;
        if (_rd != null)
        {
            FreeSet(); Free(ref _pipeline); Free(ref _framebuffer); Free(ref _depth);
            Free(ref _vertices); Free(ref _parameters); Free(ref _shader);
            Free(ref _artMask); Free(ref _artMaskSampler);
            foreach (Rid set in _spriteSets.Values) if (_rd.UniformSetIsValid(set)) _rd.FreeRid(set);
            _spriteSets.Clear(); _whiteSpriteSet = default;
            Free(ref _whiteSprite); Free(ref _spriteSampler);
        }
        _rd = null; _resolution = _vertexCount = 0;
        _vertexCapacity = _parameterCapacity = 0; _artMaskVersion = 0;
        _snapshotVertices = _casterCount = _lastCasterCount = 0;
        _casterTextures = Array.Empty<Rid>();
        _uploadedSnapshot = _coveredSnapshot = null; _hasDraw = false;
        KnownReceiverCellCount = UnknownReceiverCellCount = 0;
        _vertexUpload = _parameterUpload = Array.Empty<byte>(); _known = Array.Empty<uint>();
    }

    private const string VertexGlsl = """
        #version 450
        layout(set=0,binding=0,std430) readonly buffer Vertices { vec4 vertices[]; };
        layout(push_constant,std430) uniform CardPush { uint base; } card_base;
        layout(set=0,binding=1,std430) readonly buffer Parameters {
            vec4 row_u; vec4 row_v; vec4 row_depth; vec4 bounds;
            vec4 info; vec4 sun; vec4 domain; vec4 origin; uint known[];
        } physical;
        layout(location=0) flat out int art_cell;
        layout(location=1) out vec2 art_uv;
        void main() {
            int vi=gl_VertexIndex+int(card_base.base);
            vec4 p=vertices[vi*2];
            vec4 au=vertices[vi*2+1];
            art_cell=int(floor(au.z+0.5));
            art_uv=au.xy;
            p.xy-=physical.origin.xy;
            vec3 q=vec3(dot(physical.row_u,p),dot(physical.row_v,p),dot(physical.row_depth,p));
            gl_Position=vec4(q.xy*2.0-1.0,q.z,1.0);
        }
        """;
    private const string FragmentGlsl = """
        #version 450
        layout(set=0,binding=2) uniform sampler2D art_mask;
        // PORT DEVIATION (GUO): sprite card textures (mobiles, trees) at set 1.
        layout(set=1,binding=0) uniform sampler2D sprite_alpha;
        layout(location=0) flat in int art_cell;
        layout(location=1) in vec2 art_uv;
        void main() {
            // PORT DEVIATION (GUO): a window's transparent native texel is a real
            // opening in the sun depth raster, so daylight crosses the aperture.
            if(art_cell>=0) {
                vec2 uv=clamp(art_uv,vec2(0.0),vec2(0.999));
                vec2 atlas=(vec2(float(art_cell%16),float(art_cell/16))+uv)*0.0625;
                if(textureLod(art_mask,atlas,0.0).r<0.5) discard;
            } else if(art_cell==-2) {
                // A sprite card blocks daylight only where its native art is opaque.
                if(textureLod(sprite_alpha,clamp(art_uv,vec2(0.0),vec2(1.0)),0.0).a<0.5) discard;
            }
        }
        """;
}
