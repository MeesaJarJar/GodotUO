// SPDX-License-Identifier: BSD-2-Clause
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Godot;
using RD = Godot.RenderingDevice;

namespace GUO.Renderer.DepthWorld;

internal sealed partial class OrderedWorldDevice
{
    // Transport-only values live in the optimized GUO assembly. GodotSharp's
    // editor Debug value constructors need not run for every captured corner.
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    internal struct Float4 : IEquatable<Float4>
    {
        public float X, Y, Z, W;
        public Float4(float x, float y, float z, float w) { X = x; Y = y; Z = z; W = w; }
        public readonly bool Equals(Float4 other) => X.Equals(other.X) && Y.Equals(other.Y)
            && Z.Equals(other.Z) && W.Equals(other.W);
        public override readonly bool Equals(object obj) => obj is Float4 other && Equals(other);
        public override readonly int GetHashCode() => HashCode.Combine(X, Y, Z, W);
    }

    // Four 48-byte corners per quad. The vertex shader expands the selected diagonal.
    // Position is batcher-local; the occurrence state supplies its exact transform.
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    public struct Vertex
    {
        public Float4 PositionUv; // xy position, zw normalized UV
        public Float4 PackedHue;  // existing encoded modulate RGBA, transport precision matched
        public Float4 Normal;     // xyz interpolated land normal; w selects the canvas-rect diagonal
    }

    // One exact composed transform per ordered occurrence, never per resident
    // geometry slot. Plain floats avoid per-quad GodotSharp value constructors.
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    public struct State
    {
        public float Xx, Yx, OriginX;
        public uint ArtSlot;
        public float Xy, Yy, OriginY, Pad1;
    }

    // The geometry cache has a separate unique-quad bound. Repeated geometry
    // may appear more often, but the occurrence buffers must remain bounded too.
    internal const int MaxOccurrences = 262144;

    // Four 16-byte blocks, 64 bytes total; exactly matches the shader push block.
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    public struct Push
    {
        public Vector4 Row0;       // matrix xx, yx, origin.x, brightlight
        public Vector4 Row1;       // matrix xy, yy, origin.y, circle radius in target pixels
        public Vector4 Screen;     // width, height, circle center x, circle center y
        public uint FirstVertex;
        public uint Reserved0, Reserved1, Reserved2;
    }

    // These are RenderingServer texture RIDs, not RD RIDs. Hold their Texture2D
    // owners alive in the immutable frame ticket. All three textures must exist.
    public readonly record struct Textures(Rid ArtRs, Rid HueRs, Rid LightRs);
    internal const int ArtSlots = 4;

    // Original views only. Unused slots repeat Art0, so every descriptor is valid.
    // The same shape keys both captured RS bindings and their validated raw RD views.
    public readonly record struct TextureSet(Rid Art0, Rid Art1, Rid Art2, Rid Art3, Rid Hue, Rid Light)
    {
        public TextureSet(Textures textures) : this(textures.ArtRs, textures.ArtRs, textures.ArtRs,
            textures.ArtRs, textures.HueRs, textures.LightRs) { }

        public int FindArt(Rid art, int count)
        {
            if (Art0 == art) return 0;
            if (count > 1 && Art1 == art) return 1;
            if (count > 2 && Art2 == art) return 2;
            if (count > 3 && Art3 == art) return 3;
            return -1;
        }

        public TextureSet WithArt(int slot, Rid art) => slot switch
        {
            1 => this with { Art1 = art },
            2 => this with { Art2 = art },
            3 => this with { Art3 = art },
            _ => throw new ArgumentOutOfRangeException(nameof(slot)),
        };
    }

    public struct Segment
    {
        public uint FirstVertex, VertexCount;
        public TextureSet Textures;
        public Segment(uint firstVertex, uint vertexCount, TextureSet textures)
        { FirstVertex = firstVertex; VertexCount = vertexCount; Textures = textures; }
    }

    // Create the wrapper on the main thread. The API's C# spelling is Texture2Drd.
    public Texture2Drd Presenter { get; } = new();
    public Vector2I Size { get; private set; }
    private RD _rd;
    private Rid _shader, _pipeline, _color, _framebuffer, _sampler, _storage, _orderStorage, _stateStorage, _storageSet;

    // PORT DEVIATION (GUO): Stage 1 parallax occlusion on statics. 0 is off.
    // Session only: -parallax <0..1> or --parallax [value] set it, and it is
    // ignored unless SpeedModeNormalMaps is on. The wall assumption is the
    // fixed iso camera looking at a SE-facing face (see the shaders).
    internal static float ParallaxDepth;
    internal const float DefaultParallaxDepth = 0.35f;

    // PORT DEVIATION (GUO): Stage 1 displacement mapping. The colour vertex
    // shaders expand each static quad into a DisplacementSteps x
    // DisplacementSteps grid and move the vertices along the assumed wall
    // face by height * scale. 0 is off (the base pipeline, no extra vertices).
    internal static float DisplacementScale;
    internal const float DefaultDisplacementScale = 1f;
    internal const float MaxDisplacementScale = 2f;
    // Compile-time for the displaced variant; --displacement-steps N at start.
    internal static int DisplacementSteps = 8;
    private string _vertexGlsl, _fragmentGlsl, _residentVertexGlsl;
    private Rid _displacedShader, _displacedResidentShader;
    private Rid _displacedPipeline, _displacedResidentPipeline;
    // Change-only diagnostic and the per-frame answer the light pass reads.
    private static string _lastDisplacementState;
    private static string _lastDisplacementError;
    private bool _displacementActive;
    // The grid size the displaced variants were compiled with.
    private int _displacedSteps;

    private static float EffectiveParallax()
        => ParallaxDepth > 0f
            && Configuration.ProfileManager.CurrentProfile?.SpeedModeNormalMaps == true
            ? Math.Clamp(ParallaxDepth, 0f, 1f)
            : 0f;

    private static float EffectiveDisplacement()
        => DisplacementScale > 0f
            && Configuration.ProfileManager.CurrentProfile?.SpeedModeNormalMaps == true
            ? Math.Clamp(DisplacementScale, 0f, MaxDisplacementScale)
            : 0f;

    // 1x1 flat normal + zero height for an art page with no packed normal page.
    private Rid _flatNormal;
    // One vec4: x = parallax depth (0 off), yzw reserved. Set 0 binding 3 of the
    // colour pipelines; the fragment reads it to gate the POM loop.
    private Rid _parallaxBuffer;
    private Rid _retiredColor;
    // ADR-0044 Depth World: a depth attachment, and chunk land/statics drawn
    // from resident buffers by a second pipeline before the ordered stream.
    private bool _depthMode;
    private Rid _depth, _residentShader, _residentPipeline, _residentQuads, _residentVisible, _residentSet;
    private uint _residentQuadCapacity, _residentVisibleCapacity;
    internal static long ResidentBytes, ResidentDrawCalls;
    private uint _capacityBytes, _orderCapacityBytes, _stateCapacityBytes;
    internal static long TextureSetHits, TextureSetMisses;
    private byte[] _appliedStates = Array.Empty<byte>();
    private int _appliedStateBytes;
    private bool _statesValid;
    private readonly OrderedWorldResidency _resident = new();
    internal static long GeometryBytes, OrderBytes, UploadCalls, DirtyQuads, BufferGrowths, CacheEvictions;
    internal static long StateBytes, StateUploadCalls, ChangedStateStreams, StateBufferGrowths, TextureRuns, TextureBatches, Occurrences;
    // Latest transaction for this diagnostic device, not a sum over instances.
    internal static uint ActiveStateBytes, StateCapacityBytes;
    internal static int CachedQuads, PeakCachedQuads;
    private readonly Dictionary<TextureSet, Rid> _textureSets = new();
    private readonly Dictionary<TextureSet, TextureSet> _resolvedTextures = new();
    private readonly HashSet<TextureSet> _usedTextureSets = new();
    private readonly List<TextureSet> _expiredTextureSets = new();
    private readonly List<TextureSet> _expiredResidentTextureSets = new();
    private readonly List<Rid> _frameTextureSets = new();
    // RT-only scratch. RenderRT consumes it through DrawListEnd before the
    // next serialized callback; no frame ticket or GPU buffer retains the array.
    private Rid[] _residentFrameTextureSets = Array.Empty<Rid>();
    internal static long ResidentScratchGrowths;
    private readonly Color[] _clear = new Color[1];

    // ALL methods with RT suffix run through RenderingServer.CallOnRenderThread.
    // Initialization/resize is a separate transaction; use canvas until published ready.
    public void InitializeRT(Vector2I size, string vertexGlsl, string fragmentGlsl, string residentVertexGlsl = null)
    {
        _depthMode = residentVertexGlsl != null;
        _vertexGlsl = vertexGlsl; _fragmentGlsl = fragmentGlsl;
        _residentVertexGlsl = residentVertexGlsl;
        if (_color.IsValid || _shader.IsValid)
            throw new InvalidOperationException("Retire the previous target before initialization.");
        if (size.X <= 0 || size.Y <= 0) throw new ArgumentOutOfRangeException(nameof(size));
        _rd = RenderingServer.GetRenderingDevice()
            ?? throw new NotSupportedException("No main RenderingDevice; keep canvas fallback.");
        if (Marshal.SizeOf<Vertex>() != 48 || Marshal.SizeOf<Float4>() != 16
            || Marshal.OffsetOf<Vertex>(nameof(Vertex.PositionUv)).ToInt32() != 0
            || Marshal.OffsetOf<Vertex>(nameof(Vertex.PackedHue)).ToInt32() != 16
            || Marshal.OffsetOf<Vertex>(nameof(Vertex.Normal)).ToInt32() != 32
            || Marshal.SizeOf<Push>() != 64
            || Marshal.SizeOf<State>() != 32 || Marshal.OffsetOf<State>(nameof(State.Xy)).ToInt32() != 16
            || Marshal.OffsetOf<State>(nameof(State.ArtSlot)).ToInt32() != 12
            || Marshal.OffsetOf<State>(nameof(State.Xx)).ToInt32() != 0
            || Marshal.OffsetOf<State>(nameof(State.Yx)).ToInt32() != 4
            || Marshal.OffsetOf<State>(nameof(State.OriginX)).ToInt32() != 8
            || Marshal.OffsetOf<State>(nameof(State.Yy)).ToInt32() != 20
            || Marshal.OffsetOf<State>(nameof(State.OriginY)).ToInt32() != 24)
            throw new InvalidOperationException("CPU/shader layout mismatch.");
        // Four literal art bindings, their four parallel normal/height pages,
        // plus hue/light. No descriptor-indexing extension.
        if (_rd.LimitGet(RD.Limit.MaxTexturesPerUniformSet) < ArtSlots * 2 + 2
            || _rd.LimitGet(RD.Limit.MaxSamplersPerUniformSet) < ArtSlots * 2 + 2
            || _rd.LimitGet(RD.Limit.MaxTexturesPerShaderStage) < ArtSlots * 2 + 2
            || _rd.LimitGet(RD.Limit.MaxSamplersPerShaderStage) < ArtSlots * 2 + 2)
            throw new NotSupportedException("Ten texture/sampler descriptors are required; use canvas.");
        Size = size;
        try
        {
            var usage = RD.TextureUsageBits.ColorAttachmentBit | RD.TextureUsageBits.SamplingBit
                | RD.TextureUsageBits.CanCopyFromBit;
            if (!_rd.TextureIsFormatSupportedForUsage(RD.DataFormat.R8G8B8A8Unorm, usage))
                throw new NotSupportedException("RGBA8 UNORM attachment/sampling unsupported.");
            using var format = new RDTextureFormat
            {
                Format = RD.DataFormat.R8G8B8A8Unorm,
                Width = (uint)size.X, Height = (uint)size.Y, Depth = 1,
                ArrayLayers = 1, Mipmaps = 1, TextureType = RD.TextureType.Type2D,
                Samples = RD.TextureSamples.Samples1, UsageBits = usage,
                IsDiscardable = false,
            };
            using var view = new RDTextureView();
            var initialTextureData = new Godot.Collections.Array<byte[]>();
            _color = _rd.TextureCreate(format, view, initialTextureData);
            Require(_color, "color texture");
            // PORT DEVIATION (GUO): Stage 1 parallax fallback. RGBA8 (128,128,255)
            // is the flat normal; alpha 0 is "no height", so a sprite with no
            // packed normal page cannot invent relief. Bound to all four normal
            // slots of such a page, exactly as the surface pass does.
            using var flatFormat = new RDTextureFormat
            {
                Format = RD.DataFormat.R8G8B8A8Unorm, Width = 1, Height = 1, Depth = 1,
                ArrayLayers = 1, Mipmaps = 1, TextureType = RD.TextureType.Type2D,
                Samples = RD.TextureSamples.Samples1,
                UsageBits = RD.TextureUsageBits.SamplingBit | RD.TextureUsageBits.CanCopyFromBit,
                IsDiscardable = false,
            };
            _flatNormal = _rd.TextureCreate(flatFormat, view,
                new Godot.Collections.Array<byte[]> { new byte[] { 128, 128, 255, 0 } });
            Require(_flatNormal, "flat normal/height texture");
            _parallaxBuffer = _rd.StorageBufferCreate(16, ReadOnlySpan<byte>.Empty,
                (RD.StorageBufferUsage)0, (RD.BufferCreationBits)0);
            Require(_parallaxBuffer, "parallax parameter buffer");
            var attachments = new Godot.Collections.Array<Rid> { _color };
            if (_depthMode)
            {
                var depthUsage = RD.TextureUsageBits.DepthStencilAttachmentBit;
                if (!_rd.TextureIsFormatSupportedForUsage(RD.DataFormat.D32Sfloat, depthUsage))
                    throw new NotSupportedException("D32 depth attachment unsupported.");
                using var depthFormat = new RDTextureFormat
                {
                    Format = RD.DataFormat.D32Sfloat,
                    Width = (uint)size.X, Height = (uint)size.Y, Depth = 1,
                    ArrayLayers = 1, Mipmaps = 1, TextureType = RD.TextureType.Type2D,
                    Samples = RD.TextureSamples.Samples1, UsageBits = depthUsage,
                };
                using var depthView = new RDTextureView();
                _depth = _rd.TextureCreate(depthFormat, depthView, new Godot.Collections.Array<byte[]>());
                Require(_depth, "depth texture");
                attachments.Add(_depth);
            }
            _framebuffer = _rd.FramebufferCreate(attachments, RD.InvalidId, 1);
            Require(_framebuffer, "framebuffer");

            using var sampler = new RDSamplerState
            {
                MagFilter = RD.SamplerFilter.Nearest, MinFilter = RD.SamplerFilter.Nearest,
                MipFilter = RD.SamplerFilter.Nearest,
                RepeatU = RD.SamplerRepeatMode.ClampToEdge,
                RepeatV = RD.SamplerRepeatMode.ClampToEdge,
                RepeatW = RD.SamplerRepeatMode.ClampToEdge,
                MinLod = 0, MaxLod = 0, UseAnisotropy = false, EnableCompare = false,
            };
            _sampler = _rd.SamplerCreate(sampler);
            Require(_sampler, "nearest sampler");

            using var source = new RDShaderSource
            {
                Language = RD.ShaderLanguage.Glsl,
                SourceVertex = vertexGlsl, SourceFragment = fragmentGlsl,
            };
            using RDShaderSpirV spirv = _rd.ShaderCompileSpirVFromSource(source, true);
            if (!string.IsNullOrEmpty(spirv.CompileErrorVertex)
                || !string.IsNullOrEmpty(spirv.CompileErrorFragment))
                throw new InvalidOperationException(spirv.CompileErrorVertex + "\n" + spirv.CompileErrorFragment);
            OrderedWorldShaderContract.Validate(spirv.BytecodeVertex, spirv.BytecodeFragment);
            _shader = _rd.ShaderCreateFromSpirV(spirv, "guo_ordered_world_lab");
            Require(_shader, "shader");

            using var raster = new RDPipelineRasterizationState
            {
                CullMode = RD.PolygonCullMode.Disabled, Wireframe = false,
                DiscardPrimitives = false, EnableDepthClamp = false,
            };
            using var samples = new RDPipelineMultisampleState
            {
                SampleCount = RD.TextureSamples.Samples1, EnableSampleShading = false,
                EnableAlphaToCoverage = false, EnableAlphaToOne = false,
            };
            // ADR-0044 1: LessEqual, depth write on for every category.
            using var depth = new RDPipelineDepthStencilState
            {
                EnableDepthTest = _depthMode, EnableDepthWrite = _depthMode, EnableStencil = false,
                DepthCompareOperator = RD.CompareOperator.LessOrEqual,
            };
            using var blendAttachment = new RDPipelineColorBlendStateAttachment
            {
                EnableBlend = true,
                SrcColorBlendFactor = RD.BlendFactor.One,
                DstColorBlendFactor = RD.BlendFactor.OneMinusSrcAlpha,
                ColorBlendOp = RD.BlendOperation.Add,
                SrcAlphaBlendFactor = RD.BlendFactor.One,
                DstAlphaBlendFactor = RD.BlendFactor.OneMinusSrcAlpha,
                AlphaBlendOp = RD.BlendOperation.Add,
                WriteR = true, WriteG = true, WriteB = true, WriteA = true,
            };
            var blendAttachments = new Godot.Collections.Array<RDPipelineColorBlendStateAttachment> { blendAttachment };
            using var blend = new RDPipelineColorBlendState { EnableLogicOp = false, Attachments = blendAttachments };
            var specializations = new Godot.Collections.Array<RDPipelineSpecializationConstant>();
            _pipeline = _rd.RenderPipelineCreate(_shader, _rd.FramebufferGetFormat(_framebuffer),
                RD.InvalidId, RD.RenderPrimitive.Triangles, raster, samples, depth, blend,
                (RD.PipelineDynamicStateFlags)0, 0, specializations);
            Require(_pipeline, "pipeline");
            if (!_rd.RenderPipelineIsValid(_pipeline)) throw new InvalidOperationException("Invalid pipeline.");
            if (_depthMode)
            {
                using var residentSource = new RDShaderSource
                {
                    Language = RD.ShaderLanguage.Glsl,
                    SourceVertex = residentVertexGlsl, SourceFragment = fragmentGlsl,
                };
                using RDShaderSpirV residentSpirv = _rd.ShaderCompileSpirVFromSource(residentSource, true);
                if (!string.IsNullOrEmpty(residentSpirv.CompileErrorVertex)
                    || !string.IsNullOrEmpty(residentSpirv.CompileErrorFragment))
                    throw new InvalidOperationException(residentSpirv.CompileErrorVertex + "\n" + residentSpirv.CompileErrorFragment);
                _residentShader = _rd.ShaderCreateFromSpirV(residentSpirv, "guo_depth_world_resident");
                Require(_residentShader, "resident shader");
                _residentPipeline = _rd.RenderPipelineCreate(_residentShader, _rd.FramebufferGetFormat(_framebuffer),
                    RD.InvalidId, RD.RenderPrimitive.Triangles, raster, samples, depth, blend,
                    (RD.PipelineDynamicStateFlags)0, 0, specializations);
                Require(_residentPipeline, "resident pipeline");
            }
            Presenter.TextureRdRid = _color; // RS wrapper of our owned main-device texture.
            Free(ref _retiredColor); // Replace the wrapper's dependent view before retiring its old source.
        }
        catch { DisposeRT(); throw; }
    }

    private static void Require(Rid rid, string name)
    {
        if (!rid.IsValid) throw new InvalidOperationException("Could not create/resolve " + name);
    }

    private void EnsureStorageRT(uint neededBytes, uint neededOrderBytes, uint neededStateBytes)
    {
        if (neededBytes > _capacityBytes || neededOrderBytes > _orderCapacityBytes || neededStateBytes > _stateCapacityBytes)
            Free(ref _storageSet);
        if (neededBytes > _capacityBytes)
        {
            _resident.InvalidateGeometry(); // A new allocation has no applied slots.
            GrowBuffer(ref _storage, ref _capacityBytes, neededBytes);
        }
        if (neededOrderBytes > _orderCapacityBytes)
        {
            _resident.InvalidateOrder(); // Identical IDs still need upload into a new buffer.
            GrowBuffer(ref _orderStorage, ref _orderCapacityBytes, neededOrderBytes);
        }
        if (neededStateBytes > _stateCapacityBytes)
        {
            _statesValid = false;
            GrowBuffer(ref _stateStorage, ref _stateCapacityBytes, neededStateBytes);
            StateBufferGrowths++;
        }
        StateCapacityBytes = _stateCapacityBytes;
        if (_storageSet.IsValid) return;
        using var u = new RDUniform { UniformType = RD.UniformType.StorageBuffer, Binding = 0 };
        u.AddId(_storage);
        using var order = new RDUniform { UniformType = RD.UniformType.StorageBuffer, Binding = 1 };
        order.AddId(_orderStorage);
        using var state = new RDUniform { UniformType = RD.UniformType.StorageBuffer, Binding = 2 };
        state.AddId(_stateStorage);
        using var parallax = new RDUniform { UniformType = RD.UniformType.StorageBuffer, Binding = 3 };
        parallax.AddId(_parallaxBuffer);
        var uniforms = new Godot.Collections.Array<RDUniform> { u, order, state, parallax };
        _storageSet = _rd.UniformSetCreate(uniforms, _shader, 0);
        Require(_storageSet, "storage set");
    }

    private void GrowBuffer(ref Rid buffer, ref uint capacity, uint needed)
    {
        uint next = Math.Max(4096u, capacity);
        while (next < needed) next = checked(next * 2);
        Free(ref buffer);
        capacity = 0;
        buffer = _rd.StorageBufferCreate(next, ReadOnlySpan<byte>.Empty,
            (RD.StorageBufferUsage)0, (RD.BufferCreationBits)0);
        Require(buffer, "resident storage buffer");
        capacity = next;
        BufferGrowths++;
    }

    private void UploadResidentRT(ReadOnlySpan<OrderedWorldResidency.Occurrence> occurrences, ReadOnlySpan<OrderedWorldResidency.Quad> dynamic, ReadOnlySpan<State> states)
    {
        long evictions = _resident.Evictions;
        try
        {
            _resident.Prepare(occurrences, dynamic);
            CachedQuads = _resident.Count;
            PeakCachedQuads = Math.Max(PeakCachedQuads, CachedQuads);
            if (_resident.Order.Length != states.Length) throw new InvalidOperationException("State/order length mismatch.");
            EnsureStorageRT(checked((uint)_resident.Count * 192), checked((uint)_resident.Order.Length * 4), checked((uint)states.Length * 32));
            int cursor = 0;
            while (_resident.NextDirty(ref cursor, out int start, out int count))
            {
                ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(_resident.Slots.Slice(start, count));
                Error error = _rd.BufferUpdate(_storage, checked((uint)start * 192), (uint)bytes.Length, bytes);
                if (error != Error.Ok) throw new InvalidOperationException("Geometry BufferUpdate: " + error);
                GeometryBytes += bytes.Length; UploadCalls++; DirtyQuads += count;
                OrderedWorldCapture.UploadedBytes += bytes.Length;
                _resident.AppliedRange(start, count);
                if (OrderedWorldCapture.InjectFailure == 3) throw new InvalidOperationException("injected during resident upload");
            }
            if (_resident.OrderDirty)
            {
                ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(_resident.Order);
                Error error = _rd.BufferUpdate(_orderStorage, 0, (uint)bytes.Length, bytes);
                if (error != Error.Ok) throw new InvalidOperationException("Order BufferUpdate: " + error);
                OrderBytes += bytes.Length; UploadCalls++;
                OrderedWorldCapture.UploadedBytes += bytes.Length;
                if (OrderedWorldCapture.InjectFailure == 4) throw new InvalidOperationException("injected during order upload");
                _resident.AppliedOrder();
            }
            ReadOnlySpan<byte> stateBytes = MemoryMarshal.AsBytes(states);
            if (!_statesValid || stateBytes.Length != _appliedStateBytes
                || !stateBytes.SequenceEqual(_appliedStates.AsSpan(0, _appliedStateBytes)))
            {
                if (_appliedStates.Length < stateBytes.Length)
                    Array.Resize(ref _appliedStates, checked((int)_stateCapacityBytes));
                if (OrderedWorldCapture.InjectFailure == 5) throw new InvalidOperationException("injected before state upload");
                Error error = _rd.BufferUpdate(_stateStorage, 0, (uint)stateBytes.Length, stateBytes);
                if (error != Error.Ok) throw new InvalidOperationException("State BufferUpdate: " + error);
                StateBytes += stateBytes.Length; StateUploadCalls++; UploadCalls++; ChangedStateStreams++;
                OrderedWorldCapture.UploadedBytes += stateBytes.Length;
                if (OrderedWorldCapture.InjectFailure == 6) throw new InvalidOperationException("injected after state upload");
                stateBytes.CopyTo(_appliedStates);
                _appliedStateBytes = stateBytes.Length;
                _statesValid = true;
            }
        }
        catch
        {
            // A partial failure never advances a validity claim. Retry all data
            // next time, even if the next frame's ordered IDs compare equal.
            _resident.InvalidateGpu();
            _statesValid = false;
            throw;
        }
        finally { CacheEvictions += _resident.Evictions - evictions; }
    }

    private void UploadResidentChunksRT(DepthWorldResident resident)
    {
        uint quadBytes = checked((uint)Math.Max(resident.QuadCount, 1) * DepthWorldResident.QuadBytes);
        uint visibleBytes = checked((uint)Math.Max(resident.MergedCount, 1) * 4);
        if (quadBytes > _residentQuadCapacity || visibleBytes > _residentVisibleCapacity)
        {
            Free(ref _residentSet);
            if (quadBytes > _residentQuadCapacity) GrowBuffer(ref _residentQuads, ref _residentQuadCapacity, quadBytes);
            if (visibleBytes > _residentVisibleCapacity) GrowBuffer(ref _residentVisible, ref _residentVisibleCapacity, visibleBytes);
            resident.Invalidate();
        }
        if (!_residentSet.IsValid)
        {
            using var q = new RDUniform { UniformType = RD.UniformType.StorageBuffer, Binding = 0 };
            q.AddId(_residentQuads);
            using var v = new RDUniform { UniformType = RD.UniformType.StorageBuffer, Binding = 1 };
            v.AddId(_residentVisible);
            // The fragment's per-frame parallax parameters (binding 3; 2 is the
            // ordered stream's state buffer and is not declared here).
            using var p = new RDUniform { UniformType = RD.UniformType.StorageBuffer, Binding = 3 };
            p.AddId(_parallaxBuffer);
            _residentSet = _rd.UniformSetCreate(new Godot.Collections.Array<RDUniform> { q, v, p }, _residentShader, 0);
            Require(_residentSet, "resident set");
        }
        try
        {
            if (resident.AllDirty)
            {
                Upload(_residentQuads, MemoryMarshal.AsBytes(resident.Quads.AsSpan(0, resident.QuadCount)), 0);
                Upload(_residentVisible, MemoryMarshal.AsBytes(resident.Merged.AsSpan(0, resident.MergedCount)), 0);
            }
            else
            {
                foreach (var (start, count) in resident.DirtyQuads)
                    Upload(_residentQuads, MemoryMarshal.AsBytes(resident.Quads.AsSpan(start, count)), (uint)start * DepthWorldResident.QuadBytes);
                // The merged list is small and rebuilt whole when visibility changes.
                if (resident.MergedDirty)
                    Upload(_residentVisible, MemoryMarshal.AsBytes(resident.Merged.AsSpan(0, resident.MergedCount)), 0);
            }
            resident.Uploaded();
        }
        catch { resident.Invalidate(); throw; }
    }

    private void Upload(Rid buffer, ReadOnlySpan<byte> bytes, uint offset)
    {
        if (bytes.IsEmpty) return;
        Error error = _rd.BufferUpdate(buffer, offset, (uint)bytes.Length, bytes);
        if (error != Error.Ok) throw new InvalidOperationException("Resident BufferUpdate: " + error);
        ResidentBytes += bytes.Length; UploadCalls++;
    }

    private Rid ResolveTextureRT(Rid texture)
    {
        Rid raw = RenderingServer.TextureGetRdTexture(texture, false);
        if (!_rd.TextureIsValid(raw))
            throw new InvalidOperationException("Borrowed texture unavailable; use canvas for the entire frame.");
        return raw;
    }

    private Rid TextureSetRT(TextureSet textures) => TextureSetRT(textures, _shader, _textureSets);

    // PORT DEVIATION (GUO): Stage 1 parallax. An art page's parallel normal
    // page carries the normal in RGB and the derived height in alpha. The two
    // atlases are packed in lockstep, so the sprite's art UV is its normal UV.
    // No page: a 1x1 flat normal with zero height, so the shader's size check
    // can skip the loop without inventing relief.
    private Rid ColorNormalPageRT(Rid artPage)
    {
        if (GUO.Renderer.Arts.Art.TryGetNormalPage(artPage, out Rid normalPage))
        {
            try { return ResolveTextureRT(normalPage); }
            catch { /* page torn down; fall through */ }
        }
        return _flatNormal.IsValid ? _flatNormal : _color;
    }

    private readonly Dictionary<TextureSet, Rid> _residentTextureSets = new();

    private Rid TextureSetRT(TextureSet textures, Rid shader, Dictionary<TextureSet, Rid> cache)
    {
        long textureSetStart = GUO.Utility.RuntimeTimings.Now();
        // false selects the raw view: palette/art bytes must not be sRGB-decoded.
        if (!_resolvedTextures.TryGetValue(textures, out var key))
        {
            key = new TextureSet(ResolveTextureRT(textures.Art0), ResolveTextureRT(textures.Art1),
                ResolveTextureRT(textures.Art2), ResolveTextureRT(textures.Art3),
                ResolveTextureRT(textures.Hue), ResolveTextureRT(textures.Light));
            _resolvedTextures.Add(textures, key);
        }
        _usedTextureSets.Add(key);
        if (cache.TryGetValue(key, out Rid existing) && _rd.UniformSetIsValid(existing))
        {
            TextureSetHits++;
            GUO.Utility.RuntimeTimings.Add(GUO.Utility.RuntimeTimings.Stage.TextureSetRT, textureSetStart);
            return existing;
        }
        TextureSetMisses++;
        // An invalid existing set may already have been destroyed with its dependency.
        using var a0 = SamplerUniform(new RDUniform { UniformType = RD.UniformType.SamplerWithTexture, Binding = 0 }, key.Art0);
        using var a1 = SamplerUniform(new RDUniform { UniformType = RD.UniformType.SamplerWithTexture, Binding = 1 }, key.Art1);
        using var a2 = SamplerUniform(new RDUniform { UniformType = RD.UniformType.SamplerWithTexture, Binding = 2 }, key.Art2);
        using var a3 = SamplerUniform(new RDUniform { UniformType = RD.UniformType.SamplerWithTexture, Binding = 3 }, key.Art3);
        using var h = SamplerUniform(new RDUniform { UniformType = RD.UniformType.SamplerWithTexture, Binding = 4 }, key.Hue);
        using var l = SamplerUniform(new RDUniform { UniformType = RD.UniformType.SamplerWithTexture, Binding = 5 }, key.Light);
        // PORT DEVIATION (GUO): the four parallel normal/height pages. Derived
        // from the art pages, so this stays one set per texture batch, never
        // one per sprite.
        using var n0 = SamplerUniform(new RDUniform { UniformType = RD.UniformType.SamplerWithTexture, Binding = 6 }, ColorNormalPageRT(textures.Art0));
        using var n1 = SamplerUniform(new RDUniform { UniformType = RD.UniformType.SamplerWithTexture, Binding = 7 }, ColorNormalPageRT(textures.Art1));
        using var n2 = SamplerUniform(new RDUniform { UniformType = RD.UniformType.SamplerWithTexture, Binding = 8 }, ColorNormalPageRT(textures.Art2));
        using var n3 = SamplerUniform(new RDUniform { UniformType = RD.UniformType.SamplerWithTexture, Binding = 9 }, ColorNormalPageRT(textures.Art3));
        var uniforms = new Godot.Collections.Array<RDUniform> { a0, a1, a2, a3, h, l, n0, n1, n2, n3 };
        Rid set = _rd.UniformSetCreate(uniforms, shader, 1);
        Require(set, "texture set");
        cache[key] = set;
        GUO.Utility.RuntimeTimings.Add(GUO.Utility.RuntimeTimings.Stage.TextureSetRT, textureSetStart);
        return set;
    }

    private RDUniform SamplerUniform(RDUniform u, Rid texture)
    {
        u.AddId(_sampler); // Combined sampler binding order: sampler, then texture.
        u.AddId(texture);
        return u;
    }

    // PORT DEVIATION (GUO): Stage 1 displacement. The displaced colour shaders
    // are the same program with a grid size defined; compiled on first use so
    // the off state never pays for them. One draw per texture run remains.
    private static string DisplacedVertex(string source)
    {
        // The define must follow #version, not precede it.
        int version = source.IndexOf("#version", StringComparison.Ordinal);
        int line = version >= 0 ? source.IndexOf('\n', version) : source.IndexOf('\n');
        return source.Insert(line + 1, "#define DISPLACEMENT_STEPS " + DisplacementSteps + "\n");
    }

    private Rid CompileVertexVariantRT(string vertex, string name)
    {
        using var src = new RDShaderSource
        {
            Language = RD.ShaderLanguage.Glsl,
            SourceVertex = vertex,
            SourceFragment = _fragmentGlsl,
        };
        using RDShaderSpirV spirv = _rd.ShaderCompileSpirVFromSource(src, true);
        if (!string.IsNullOrEmpty(spirv.CompileErrorVertex) || !string.IsNullOrEmpty(spirv.CompileErrorFragment))
            throw new InvalidOperationException(spirv.CompileErrorVertex + "\n" + spirv.CompileErrorFragment);
        Rid shader = _rd.ShaderCreateFromSpirV(spirv, name);
        Require(shader, name);
        return shader;
    }

    private Rid DisplacedPipelineRT(Rid shader)
    {
        using var raster = new RDPipelineRasterizationState
        {
            CullMode = RD.PolygonCullMode.Disabled, Wireframe = false,
            DiscardPrimitives = false, EnableDepthClamp = false,
        };
        using var samples = new RDPipelineMultisampleState
        {
            SampleCount = RD.TextureSamples.Samples1, EnableSampleShading = false,
            EnableAlphaToCoverage = false, EnableAlphaToOne = false,
        };
        using var depth = new RDPipelineDepthStencilState
        {
            EnableDepthTest = _depthMode, EnableDepthWrite = _depthMode, EnableStencil = false,
            DepthCompareOperator = RD.CompareOperator.LessOrEqual,
        };
        using var blendAttachment = new RDPipelineColorBlendStateAttachment
        {
            EnableBlend = true,
            SrcColorBlendFactor = RD.BlendFactor.One,
            DstColorBlendFactor = RD.BlendFactor.OneMinusSrcAlpha,
            ColorBlendOp = RD.BlendOperation.Add,
            SrcAlphaBlendFactor = RD.BlendFactor.One,
            DstAlphaBlendFactor = RD.BlendFactor.OneMinusSrcAlpha,
            AlphaBlendOp = RD.BlendOperation.Add,
            WriteR = true, WriteG = true, WriteB = true, WriteA = true,
        };
        using var blend = new RDPipelineColorBlendState
        {
            EnableLogicOp = false,
            Attachments = new Godot.Collections.Array<RDPipelineColorBlendStateAttachment> { blendAttachment },
        };
        var specializations = new Godot.Collections.Array<RDPipelineSpecializationConstant>();
        Rid pipeline = _rd.RenderPipelineCreate(shader, _rd.FramebufferGetFormat(_framebuffer),
            RD.InvalidId, RD.RenderPrimitive.Triangles, raster, samples, depth, blend,
            (RD.PipelineDynamicStateFlags)0, 0, specializations);
        Require(pipeline, "displaced pipeline");
        if (!_rd.RenderPipelineIsValid(pipeline))
            throw new InvalidOperationException("Invalid displaced pipeline.");
        return pipeline;
    }

    private Rid DisplacedColorRT(bool resident)
    {
        if (resident)
        {
            if (!_displacedResidentPipeline.IsValid)
            {
                _displacedResidentShader = CompileVertexVariantRT(
                    DisplacedVertex(_residentVertexGlsl), "guo_dw_resident_displaced");
                _displacedResidentPipeline = DisplacedPipelineRT(_displacedResidentShader);
            }
            return _displacedResidentPipeline;
        }
        if (!_displacedPipeline.IsValid)
        {
            _displacedShader = CompileVertexVariantRT(DisplacedVertex(_vertexGlsl), "guo_dw_displaced");
            _displacedPipeline = DisplacedPipelineRT(_displacedShader);
        }
        return _displacedPipeline;
    }

    // PORT DEVIATION (GUO): displacement provenance. Samples the packed height
    // alpha for the first few non-land statics so the owner can see whether the
    // offset is non-zero and whether the art-luminance fallback is in use.
    private static bool TrySampleQuadHeight(Rid art, in Vertex a, in Vertex b, in Vertex c,
        in Vertex d, out Vector2 uvMin, out Vector2 uvMax, out int maxAlpha, out int pageW,
        out int pageH)
    {
        uvMin = new Vector2(
            Mathf.Min(Mathf.Min(a.PositionUv.Z, b.PositionUv.Z), Mathf.Min(c.PositionUv.Z, d.PositionUv.Z)),
            Mathf.Min(Mathf.Min(a.PositionUv.W, b.PositionUv.W), Mathf.Min(c.PositionUv.W, d.PositionUv.W)));
        uvMax = new Vector2(
            Mathf.Max(Mathf.Max(a.PositionUv.Z, b.PositionUv.Z), Mathf.Max(c.PositionUv.Z, d.PositionUv.Z)),
            Mathf.Max(Mathf.Max(a.PositionUv.W, b.PositionUv.W), Mathf.Max(c.PositionUv.W, d.PositionUv.W)));
        return GUO.Renderer.Arts.Art.TrySampleNormalHeightMax(art, uvMin, uvMax, out maxAlpha,
            out pageW, out pageH);
    }

    private void LogDisplacementSamples(DepthWorldResident resident,
        ReadOnlySpan<OrderedWorldResidency.Occurrence> occurrences,
        ReadOnlySpan<OrderedWorldResidency.Quad> dynamic, ReadOnlySpan<Segment> segments,
        int landEnd, float displacement)
    {
        int shown = 0;
        if (resident != null)
        {
            foreach (DepthWorldResident.Draw draw in resident.Draws)
            {
                if (draw.Land || draw.Count == 0 || draw.VisibleBase >= resident.Merged.Length)
                {
                    continue;
                }

                uint vi = resident.Merged[draw.VisibleBase];
                if (vi >= resident.Quads.Length)
                {
                    continue;
                }

                ref DepthWorldResident.Quad q = ref resident.Quads[vi];
                if (!TrySampleQuadHeight(draw.Textures.Art0, q.A, q.B, q.C, q.D, out Vector2 min,
                        out Vector2 max, out int alpha, out int pw, out int ph))
                {
                    continue;
                }

                GD.Print($"[displacement] sample=resident uv=({min.X:0.000},{min.Y:0.000})-" +
                    $"({max.X:0.000},{max.Y:0.000}) maxNormalAlpha={alpha}/255 page={pw}x{ph} " +
                    $"normalOffsetPx={alpha / 255f * displacement * 10f:0.0} " +
                    $"artFallback={(alpha <= 0 ? "on" : "off")}");
                if (++shown >= 3) return;
            }
        }

        for (int i = 0; i < segments.Length && shown < 3; i++)
        {
            if (resident != null && segments[i].FirstVertex < landEnd * 6)
            {
                continue;
            }

            int occurrence = (int)(segments[i].FirstVertex / 6);
            if (occurrence >= occurrences.Length)
            {
                continue;
            }

            ref readonly OrderedWorldResidency.Quad q = ref occurrences[occurrence].Get(dynamic);
            if (!TrySampleQuadHeight(segments[i].Textures.Art0, q.A, q.B, q.C, q.D,
                    out Vector2 min, out Vector2 max, out int alpha, out int pw, out int ph))
            {
                continue;
            }

            GD.Print($"[displacement] sample=ordered uv=({min.X:0.000},{min.Y:0.000})-" +
                $"({max.X:0.000},{max.Y:0.000}) maxNormalAlpha={alpha}/255 page={pw}x{ph} " +
                $"normalOffsetPx={alpha / 255f * displacement * 10f:0.0} " +
                $"artFallback={(alpha <= 0 ? "on" : "off")}");
            shown++;
        }
    }

    // Each call records exactly one target image for one immutable frame ticket.
    // opaqueBackdrop=true for ALL world content; false is diagnostic sorted-only
    // compositing and is not generally byte-exact for translucent pixels.
    public void RenderRT(ReadOnlySpan<OrderedWorldResidency.Occurrence> occurrences, ReadOnlySpan<OrderedWorldResidency.Quad> dynamic,
        ReadOnlySpan<State> states, ReadOnlySpan<Segment> segments, int textureRuns, in Push frame, bool opaqueBackdrop,
        DepthWorldResident resident = null, int cameraX = 0, int cameraY = 0, int maxGroundZ = 127, int landEnd = 0)
    {
        if (frame.Screen.X != Size.X || frame.Screen.Y != Size.Y)
            throw new InvalidOperationException("Stale target dimensions.");
        if (states.Length > MaxOccurrences || states.Length != occurrences.Length)
            throw new InvalidOperationException("Invalid ordered state stream.");
        if (textureRuns < segments.Length || textureRuns > states.Length)
            throw new InvalidOperationException("Invalid ordered texture-run count.");
        foreach (State state in states)
            if (state.ArtSlot >= ArtSlots) throw new InvalidOperationException("Invalid ordered art selector; use canvas.");
        _frameTextureSets.Clear();
        _usedTextureSets.Clear();
        _resolvedTextures.Clear();
        uint next = 0;
        foreach (Segment segment in segments)
        {
            if (segment.FirstVertex != next || segment.VertexCount == 0 || segment.VertexCount % 6 != 0)
                throw new InvalidOperationException("Segments must partition the original ordered triangle stream.");
            next = checked(next + segment.VertexCount);
            if (next / 6 > (uint)occurrences.Length) throw new InvalidOperationException("Out-of-range draw.");
            _frameTextureSets.Add(TextureSetRT(segment.Textures));
        }
        if (next / 6 != (uint)occurrences.Length) throw new InvalidOperationException("Incomplete command stream.");
        if (resident != null && !_depthMode) throw new InvalidOperationException("Resident chunks need the depth target.");
        int residentDrawCount = resident?.Draws.Count ?? 0;
        if (_residentFrameTextureSets.Length < residentDrawCount)
        {
            Array.Resize(ref _residentFrameTextureSets, Math.Max(residentDrawCount, Math.Max(16, _residentFrameTextureSets.Length * 2)));
            ResidentScratchGrowths++;
        }
        Rid[] residentSets = _residentFrameTextureSets;
        if (resident != null)
        {
            for (int i = 0; i < resident.Draws.Count; i++)
                residentSets[i] = TextureSetRT(resident.Draws[i].Textures, _residentShader, _residentTextureSets);
            long residentUploadStart = GUO.Utility.RuntimeTimings.Now();
            UploadResidentChunksRT(resident);
            GUO.Utility.RuntimeTimings.Add(GUO.Utility.RuntimeTimings.Stage.ResidentUpload, residentUploadStart);
        }
        if (!occurrences.IsEmpty)
        {
            UploadResidentRT(occurrences, dynamic, states);
        }
        else
        {
            // No storage binding or zero-length BufferUpdate is needed. The
            // target still clears below. Regrowth must upload the active stream.
            _appliedStateBytes = 0;
            _statesValid = true;
        }
        ActiveStateBytes = checked((uint)states.Length * 32);
        Occurrences += states.Length;
        TextureRuns += textureRuns;
        TextureBatches += segments.Length;

        // PORT DEVIATION (GUO): colour-pass parameters. x = soft POM depth
        // (fragment), y = displacement scale (vertex), z = the tiny depth
        // nudge that makes tall bricks win the depth test inside the quad.
        float displacement = EffectiveDisplacement();
        // Displacement is the primary proof; when it is on, do not also shift
        // the fragment UV (POM stays the cheaper fallback when it is off).
        float parallax = displacement > 0f ? 0f : EffectiveParallax();
        Span<float> parallaxParams = stackalloc float[4] { parallax, displacement, 2e-6f, 0f };
        Upload(_parallaxBuffer, MemoryMarshal.AsBytes(parallaxParams), 0);
        // PORT DEVIATION (GUO): the lab can change the grid size; the
        // displaced variants bake STEPS at compile time, so rebuild them.
        if (displacement > 0f && _displacedSteps != DisplacementSteps)
        {
            bool rebuilt = _displacedPipeline.IsValid || _displacedResidentPipeline.IsValid;
            Free(ref _displacedPipeline);
            Free(ref _displacedResidentPipeline);
            Free(ref _displacedShader);
            Free(ref _displacedResidentShader);
            _displacedSteps = DisplacementSteps;
            if (rebuilt)
            {
                GD.Print($"[displacement] steps changed to {DisplacementSteps}; " +
                    "variants recompile.");
            }
        }

        bool displacementVariant = false;
        Rid residentPipeline = _residentPipeline;
        Rid orderedPipeline = _pipeline;
        if (displacement > 0f)
        {
            try
            {
                // The resident variant exists only in the depth target; the
                // ordered stream is the one every colour frame has.
                if (_residentVertexGlsl != null)
                    residentPipeline = DisplacedColorRT(true);
                orderedPipeline = DisplacedColorRT(false);
                displacementVariant = true;
            }
            catch (Exception error)
            {
                // Keep the world drawable on the base pipeline; the log names
                // the shader that failed so the owner is not guessing. Once per
                // distinct error, not once per frame.
                if (error.Message != _lastDisplacementError)
                {
                    _lastDisplacementError = error.Message;
                    GUO.Utility.Logging.Log.Warn(
                        $"[displacement] variant compile failed; using base: {error.Message}");
                }
            }
        }

        int displacementCells = displacementVariant ? DisplacementSteps * DisplacementSteps : 1;
        _displacementActive = displacementVariant;
        string displacementState = displacement <= 0f ? "off"
            : displacementVariant ? "on" : "fallback";
        string displacementKey = FormattableString.Invariant(
            $"{displacementState}|{displacement:0.##}|{DisplacementSteps}");
        if (displacementKey != _lastDisplacementState)
        {
            _lastDisplacementState = displacementKey;
            // The owner's scene counts: this is the exact submitted vertex
            // load for the frame the setting changed on.
            int residentQuads = 0;
            if (resident != null)
                foreach (var draw in resident.Draws) residentQuads += (int)draw.Count;
            int visibleQuads = residentQuads + occurrences.Length;
            int verts = visibleQuads * 6 * displacementCells;
            GD.Print($"[displacement] scale={displacement:0.##} " +
                $"scalePushed={parallaxParams[1]:0.##} steps={DisplacementSteps} " +
                $"variant={displacementState} " +
                $"shader={(displacementVariant ? "guo_dw_resident_displaced+guo_dw_displaced" : "base")} " +
                $"quads={visibleQuads} verts={verts} tris={verts / 3}");
            if (displacementVariant)
            {
                LogDisplacementSamples(resident, occurrences, dynamic, segments, landEnd,
                    displacement);
            }
        }

        // No uploads, allocations or texture discovery inside the open draw list.
        _clear[0] = opaqueBackdrop ? Colors.Black : Colors.Transparent;
        var clearFlags = _depthMode ? RD.DrawFlags.ClearColor0 | RD.DrawFlags.ClearDepth : RD.DrawFlags.ClearColor0;
        long list = _rd.DrawListBegin(_framebuffer, clearFlags, _clear, 1.0f, 0, null, 0);
        if (list == RD.InvalidId) throw new InvalidOperationException("DrawListBegin failed.");
        try
        {
            // CUO order: resident land, loose land, resident statics, remaining categories.
            // Depth resolves overlap; LessEqual ties retain the later submission.
            Span<Push> push = stackalloc Push[1];
            long residentDrawsStart = GUO.Utility.RuntimeTimings.Now();
            for (int phase = 0; phase < 4; phase++)
            {
            if ((phase == 0 || phase == 2) && resident != null && resident.Draws.Count != 0)
            {
                _rd.DrawListBindRenderPipeline(list, residentPipeline);
                _rd.DrawListBindUniformSet(list, _residentSet, 0);
                for (int i = 0; i < resident.Draws.Count; i++)
                {
                    var draw = resident.Draws[i];
                    if (draw.Land != (phase == 0)) continue;
                    push[0] = frame;
                    push[0].FirstVertex = draw.VisibleBase;
                    push[0].Reserved0 = unchecked((uint)cameraX);
                    push[0].Reserved1 = unchecked((uint)cameraY);
                    push[0].Reserved2 = unchecked((uint)(draw.Land ? 127 : maxGroundZ));
                    _rd.DrawListBindUniformSet(list, residentSets[i], 1);
                    _rd.DrawListSetPushConstant(list, MemoryMarshal.AsBytes(push), 64);
                    // One draw still; the displaced pipeline expands each quad
                    // into DisplacementSteps^2 grid cells procedurally.
                    _rd.DrawListDraw(list, false, 1,
                        draw.Count * 6u * (uint)displacementCells);
                    ResidentDrawCalls++;
                }
            }
            if ((phase == 1 || phase == 3) && !occurrences.IsEmpty)
            {
                _rd.DrawListBindRenderPipeline(list, orderedPipeline);
                _rd.DrawListBindUniformSet(list, _storageSet, 0);
                for (int i = 0; i < segments.Length; i++)
                {
                    bool isLand = resident != null && segments[i].FirstVertex < landEnd * 6;
                    if (isLand != (phase == 1)) continue;
                    push[0] = frame;
                    push[0].FirstVertex = segments[i].FirstVertex;
                    push[0].Reserved0 = _depthMode ? 1u : 0u; // ADR-0044: depth from the state row
                    // Probe-only negative control: the pixel oracle must catch
                    // draw-local indexing on a later texture run.
                    if (OrderedWorldCapture.InjectStateIndexFault) push[0].FirstVertex = 0;
                    _rd.DrawListBindUniformSet(list, _frameTextureSets[i], 1);
                    _rd.DrawListSetPushConstant(list, MemoryMarshal.AsBytes(push), 64);
                    // Fourth argument is a procedural VERTEX COUNT, not an offset.
                    // Base vertex is our push constant. No index/vertex array is bound.
                    _rd.DrawListDraw(list, false, 1,
                        segments[i].VertexCount * (uint)displacementCells);
                    OrderedWorldCapture.DrawCalls++;
                }
            }
            }
            GUO.Utility.RuntimeTimings.Add(GUO.Utility.RuntimeTimings.Stage.ResidentDraws, residentDrawsStart);
        }
        finally { _rd.DrawListEnd(); }
        // Uniform cache bounded to this frame's borrowed textures.
        _expiredTextureSets.Clear();
        foreach (var entry in _textureSets)
            if (!_usedTextureSets.Contains(entry.Key)) _expiredTextureSets.Add(entry.Key);
        foreach (var key in _expiredTextureSets)
        {
            Rid set = _textureSets[key];
            if (_rd.UniformSetIsValid(set)) _rd.FreeRid(set);
            _textureSets.Remove(key);
        }
        // PORT DEVIATION (GUO): the resident cache had no usage-based eviction and
        // instead dumped every set once the working set passed 512 -- which is
        // exactly the case in dense scenes (thousands of distinct resident art
        // packs), so every frame re-created the entire cache (~1100 uniform sets,
        // ~13 ms, ~2 MB of churn). Resident sets now age out the same way the
        // ordinary cache does: recreated on miss, freed when unused for a frame.
        _expiredResidentTextureSets.Clear();
        foreach (var entry in _residentTextureSets)
            if (!_usedTextureSets.Contains(entry.Key)) _expiredResidentTextureSets.Add(entry.Key);
        foreach (var key in _expiredResidentTextureSets)
        {
            Rid set = _residentTextureSets[key];
            if (_rd.UniformSetIsValid(set)) _rd.FreeRid(set);
            _residentTextureSets.Remove(key);
        }
        // Main RD submission is owned by Godot: do not call Submit(), Sync() or GetData().
    }

    private void Free(ref Rid owned)
    {
        if (owned.IsValid) _rd.FreeRid(owned);
        owned = default;
    }

    // Caller first removes this presenter's canvas commands and invalidates tickets.
    // Do not call DisposeRT twice while a frame callback still references this object.
    public void DisposeRT(bool detachPresenter = true)
    {
        _keepSpeedLightWrapper = !detachPresenter; // PORT DEVIATION (GUO) task 1152: see LightPass.DisposeLightRT
        try { DisposeSurfaceRT(); } finally { _keepSpeedLightWrapper = false; }
        if (_rd == null) return;
        // Replacement must retain the RS wrapper RID already queued by this frame.
        if (detachPresenter) Presenter.TextureRdRid = default;
        foreach (Rid set in _textureSets.Values)
            if (_rd.UniformSetIsValid(set)) _rd.FreeRid(set);
        _textureSets.Clear();
        foreach (Rid set in _residentTextureSets.Values)
            if (_rd.UniformSetIsValid(set)) _rd.FreeRid(set);
        _residentTextureSets.Clear();
        _residentFrameTextureSets = Array.Empty<Rid>();
        _resolvedTextures.Clear();
        Free(ref _residentSet);
        Free(ref _residentQuads);
        Free(ref _residentVisible);
        _residentQuadCapacity = _residentVisibleCapacity = 0;
        Free(ref _residentPipeline);
        Free(ref _residentShader);
        Free(ref _storageSet);
        Free(ref _storage);
        Free(ref _orderStorage);
        Free(ref _stateStorage);
        _resident.InvalidateGpu();
        _statesValid = false;
        Free(ref _pipeline);
        Free(ref _shader);
        Free(ref _displacedPipeline);
        Free(ref _displacedResidentPipeline);
        Free(ref _displacedShader);
        Free(ref _displacedResidentShader);
        Free(ref _framebuffer);
        Free(ref _depth);
        if (detachPresenter)
        {
            Free(ref _color);
            Free(ref _retiredColor);
        }
        else
        {
            _retiredColor = _color;
            _color = default;
        }
        Free(ref _sampler);
        Free(ref _flatNormal);
        Free(ref _parallaxBuffer);
        _capacityBytes = _orderCapacityBytes = _stateCapacityBytes = 0;
        ActiveStateBytes = StateCapacityBytes = 0;
        Size = default;
        // Dispose Presenter on the owning thread after this transaction completes.
        // Never free atlas/hue/light RIDs borrowed through TextureGetRdTexture.
    }
}
