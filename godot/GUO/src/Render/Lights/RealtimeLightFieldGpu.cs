// SPDX-License-Identifier: BSD-2-Clause
// GUO-owned (ADR-0039 amendment): the canvas light field's GPU compute pass.

using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Threading;
using Godot;
using GUO.Utility.Logging;
using RD = Godot.RenderingDevice;

namespace GUO.Renderer.Lights
{
    /// <summary>
    /// ADR-0039 GPU field: sums ambient and every source's cached reach map and
    /// writes the same RGBA8 <c>sqrt(v / 8)</c> texture the canvas target
    /// samples. The CPU half (<see cref="RealtimeLightField.Prepare"/>) stays
    /// on the game thread; the dispatch runs on the admitted render thread at
    /// <c>FramePreDraw</c>, before the target's canvas is rasterised.
    /// </summary>
    /// <remarks>
    /// The texture wrapper is created on the game thread; its RenderingDevice
    /// RID is published on the render thread. A field whose inputs did not
    /// change is never resubmitted (the scene's field gate decides), so an idle
    /// frame dispatches nothing. Every failure leaves the last good texture in
    /// place, reports <see cref="Failed"/> once, and the scene falls back to
    /// <see cref="RealtimeLightField.Compute"/> + <see cref="RealtimeLightField.FillTexture"/>.
    /// </remarks>
    internal sealed class RealtimeLightFieldGpu : IDisposable
    {
        /// <summary>Above this the reach pack is not attempted; the CPU field stays.</summary>
        internal const long MaxReachBytes = 64L * 1024 * 1024;

        private const int WorkgroupSide = 16;

        // Engine rule: no hot-path allocations. Frames and their arrays are
        // pooled; the render thread returns them after the dispatch.
        private static readonly ConcurrentQueue<PendingFrame> FramePool = new();

        /// <summary>Diagnostic A/B: <c>GUO_LIGHTS_FIELD=cpu</c> keeps the exact CPU field.</summary>
        internal const string ForceCpuKey = "GUO_LIGHTS_FIELD";

        internal static bool ForceCpu
        {
            get
            {
                string value = System.Environment.GetEnvironmentVariable(ForceCpuKey);
                return value is "cpu" or "CPU" or "off" or "0";
            }
        }

        internal static bool PlatformEligible => !OS.HasFeature("web") && !OS.HasFeature("mobile");

        /// <summary>Forward+/Mobile has a global device; Compatibility and headless do not.</summary>
        internal static bool DevicePresent
        {
            get
            {
                try { return RenderingServer.GetRenderingDevice() != null; }
                catch (Exception) { return false; }
            }
        }

        /// <summary>An idle frame's field gate: no submission, no upload, no dispatch.</summary>
        internal static bool ShouldDispatch(bool fieldChanged, bool failed) => fieldChanged && !failed;

        private readonly Texture2Drd _texture = new();
        private PendingFrame _pending;
        private DeviceState _state;
        private volatile bool _disposed;
        private volatile int _publishedWidth, _publishedHeight;
        private volatile bool _published;
        private volatile bool _failed;
        private long _lastDispatchTicks;
        private DeviceState _retiring;
        private bool _loggedReady;

        internal bool Failed => _failed;
        internal string Failure { get; private set; }
        internal int Submissions { get; private set; }
        internal int Dispatches { get; private set; }
        internal int ReachUploads { get; private set; }
        internal int RoofUploads { get; private set; }
        internal double LastDispatchMs
            => Volatile.Read(ref _lastDispatchTicks) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

        internal Texture2D Texture => _texture;

        internal RealtimeLightFieldGpu()
        {
            RenderingServer.FramePreDraw += OnPreDraw;
        }

        /// <summary>Whether a texture of this size has been written and may be sampled.</summary>
        internal bool HasField(int width, int height)
            => !_disposed && !Failed && _published && _publishedWidth == width && _publishedHeight == height;

        /// <summary>Queue this frame's prepared field. Returns false when the GPU path cannot take it.</summary>
        internal bool Submit(RealtimeLightField field)
        {
            if (_disposed || Failed || !PlatformEligible || field == null) return false;
            try
            {
                PendingFrame frame = PendingFrame.Capture(field);
                PendingFrame previous = Interlocked.Exchange(ref _pending, frame);
                previous?.Return();
                Submissions++;
                return true;
            }
            catch (Exception error)
            {
                // A pack failure must leave the scene on the exact CPU field,
                // not throw its way into the classic target for a frame.
                Fail(error);
                return false;
            }
        }

        private void OnPreDraw()
        {
            if (_disposed) return;
            PendingFrame frame = Interlocked.Exchange(ref _pending, null);
            if (frame == null) return;
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                if (!PlatformEligible) throw new NotSupportedException("web/mobile keeps the CPU field");
                RD device = RenderingServer.GetRenderingDevice()
                    ?? throw new NotSupportedException("no main RenderingDevice");
                _state ??= new DeviceState();
                _state.Dispatch(device, frame, out int reachUploads, out int roofUploads);
                ReachUploads += reachUploads;
                RoofUploads += roofUploads;
                // Texture2Drd owns the published RID: assigning a new one frees
                // the previous, so the device state never frees Published itself.
                if (_state.Field != _state.Published)
                {
                    _texture.TextureRdRid = _state.Field;
                    _state.Published = _state.Field;
                }
                _publishedWidth = frame.FineWidth;
                _publishedHeight = frame.FineHeight;
                _published = true;
                Dispatches++;
                if (!_loggedReady)
                {
                    _loggedReady = true;
                    string line = $"[realtime-lights] field compute=gpu texture={frame.FineWidth}x{frame.FineHeight} "
                        + $"sources={frame.SourceCount} dispatch=FramePreDraw";
                    Log.Trace(line);
                    GD.Print(line);
                }
            }
            catch (Exception error)
            {
                try { _state?.AbandonUnpublished(RenderingServer.GetRenderingDevice()); }
                catch (Exception) { }
                Fail(error);
            }
            finally
            {
                Volatile.Write(ref _lastDispatchTicks,
                    System.Diagnostics.Stopwatch.GetTimestamp() - started);
                frame.Return();
            }
        }

        private void Fail(Exception error)
        {
            if (_failed) return;
            _failed = true;
            Failure = error.Message;
            _published = false;
            // Keep the last texture and device resources alive: the target may
            // still hold the wrapper until the scene rebinds the CPU texture.
            string line = $"[realtime-lights] GPU field disabled, CPU field stays: {error.Message}";
            Log.Warn(line);
            GD.PrintErr(line);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            RenderingServer.FramePreDraw -= OnPreDraw;
            PendingFrame pending = Interlocked.Exchange(ref _pending, null);
            pending?.Return();
            _retiring = _state;
            _state = null;
            try
            {
                RenderingServer.CallOnRenderThread(Callable.From(() =>
                {
                    DeviceState state = _retiring;
                    _retiring = null;
                    try
                    {
                        if (RenderingServer.GetRenderingDevice() is RD device)
                        {
                            // Detach first: the wrapper owns (and frees) the
                            // published field texture.
                            _texture.TextureRdRid = default;
                            state?.Free(device);
                        }
                        else if (state != null)
                        {
                            state.AbandonUnpublished(null);
                        }
                    }
                    catch (Exception error)
                    {
                        GD.PrintErr("[realtime-lights] GPU field cleanup failed: " + error.Message);
                    }

                    _texture.Dispose();
                }));
            }
            catch (Exception)
            {
                // Shutting down: the device owns the resources now.
            }
        }

        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        internal struct GpuSource
        {
            public Vector4 XyZr;
            public Vector4 OffsetOrigin;
            public Vector4 ColorEnergy;
            public uint ReachSide, Curve, CustomOffset, CustomLength;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        private struct GpuParams
        {
            public Vector4 AmbientRoof;
            public uint OriginX, OriginY, GridW, GridH;
            public uint FineScale, FineWidth, FineHeight, SourceCount;
            public uint ReachStride, GridCells, Pad0, Pad1;
        }

        /// <summary>
        /// One frame's immutable GPU inputs: metadata, the reach maps copied out
        /// of the cache, roof flags and custom curves. Arrays are pooled and
        /// returned after the render-thread dispatch.
        /// </summary>
        internal sealed class PendingFrame
        {
            internal int OriginX, OriginY, GridW, GridH;
            internal int FineScale, FineWidth, FineHeight;
            internal Vector3 Ambient;
            internal float RoofShare;
            internal int SourceCount;
            internal GpuSource[] Sources;
            internal int MapStride;
            internal float[] MapData;
            internal int[] MapSide;
            internal int[] MapRevision;
            internal uint[] Roof;
            internal int RoofCells;
            internal int RoofRevision;
            internal float[] Curves;

            private int _returned;

            internal static PendingFrame Capture(RealtimeLightField field)
            {
                if (!FramePool.TryDequeue(out PendingFrame frame)) frame = new PendingFrame();
                Volatile.Write(ref frame._returned, 0);
                frame.OriginX = field.OriginX;
                frame.OriginY = field.OriginY;
                frame.GridW = field.Width;
                frame.GridH = field.Height;
                frame.FineScale = field.FineScale;
                frame.FineWidth = field.FineWidth;
                frame.FineHeight = field.FineHeight;
                frame.Ambient = new Vector3(field.Ambient.R, field.Ambient.G, field.Ambient.B);
                frame.RoofShare = field.RoofShare;
                frame.RoofRevision = field.RoofRevision;
                frame.RoofCells = field.Width * field.Height;

                ReadOnlySpan<RealtimeLightField.PreparedSource> prepared = field.PreparedSources;
                frame.SourceCount = prepared.Length;
                int maxSide = 0;
                int curveFloats = 0;
                for (int i = 0; i < prepared.Length; i++)
                {
                    maxSide = Math.Max(maxSide, prepared[i].Side);
                    if (prepared[i].Source.CustomCurve is { Length: > 1 } custom) curveFloats += custom.Length;
                }

                frame.MapStride = maxSide * maxSide;
                int mapFloats = Math.Max(1, frame.SourceCount * frame.MapStride);
                frame.MapData = ArrayPool<float>.Shared.Rent(mapFloats);
                frame.MapSide = ArrayPool<int>.Shared.Rent(Math.Max(1, frame.SourceCount));
                frame.MapRevision = ArrayPool<int>.Shared.Rent(Math.Max(1, frame.SourceCount));
                frame.Sources = ArrayPool<GpuSource>.Shared.Rent(Math.Max(1, frame.SourceCount));
                frame.Curves = ArrayPool<float>.Shared.Rent(Math.Max(1, curveFloats));

                int curveOffset = 0;
                for (int i = 0; i < prepared.Length; i++)
                {
                    RealtimeLightField.PreparedSource p = prepared[i];
                    float[] map = p.Map;
                    if (map != null && p.Side > 0)
                    {
                        Array.Copy(map, 0, frame.MapData, i * frame.MapStride, p.Side * p.Side);
                    }

                    frame.MapSide[i] = p.Side;
                    frame.MapRevision[i] = p.Revision;
                    uint customOffset = uint.MaxValue;
                    uint customLength = 0;
                    if (p.Source.CustomCurve is { Length: > 1 } custom)
                    {
                        customOffset = (uint)curveOffset;
                        customLength = (uint)custom.Length;
                        Array.Copy(custom, 0, frame.Curves, curveOffset, custom.Length);
                        curveOffset += custom.Length;
                    }

                    frame.Sources[i] = new GpuSource
                    {
                        XyZr = new Vector4(p.Source.X, p.Source.Y, p.Source.Z, p.Source.Radius),
                        OffsetOrigin = new Vector4(p.Source.OffsetX, p.Source.OffsetY, p.OriginX, p.OriginY),
                        ColorEnergy = new Vector4(p.Source.Color.R, p.Source.Color.G, p.Source.Color.B, p.Source.Energy),
                        ReachSide = (uint)p.Side,
                        Curve = (uint)p.Source.Curve,
                        CustomOffset = customOffset,
                        CustomLength = customLength,
                    };
                }

                frame.Roof = ArrayPool<uint>.Shared.Rent(Math.Max(1, frame.RoofCells));
                ReadOnlySpan<bool> roof = field.RoofCells;
                for (int i = 0; i < frame.RoofCells; i++) frame.Roof[i] = roof[i] ? 1u : 0u;
                return frame;
            }

            internal void Return()
            {
                if (Interlocked.Exchange(ref _returned, 1) != 0) return;
                Return(MapData);
                MapData = null;
                Return(MapSide);
                MapSide = null;
                Return(MapRevision);
                MapRevision = null;
                Return(Sources);
                Sources = null;
                Return(Roof);
                Roof = null;
                Return(Curves);
                Curves = null;
                SourceCount = 0;
                RoofCells = 0;
                FramePool.Enqueue(this);
            }

            private static void Return<T>(T[] array)
            {
                if (array != null) ArrayPool<T>.Shared.Return(array, clearArray: false);
            }
        }

        /// <summary>Render-thread-only device resources for the compute pass.</summary>
        private sealed class DeviceState
        {
            private Rid _shader, _pipeline, _params, _sources, _roof, _reach, _curves, _set;
            private int _sourceCapacity, _roofCapacity, _curveCapacity;
            private uint _reachCapacity;
            private int _reachStride;
            private int[] _slotRevision = Array.Empty<int>();
            private int[] _slotSide = Array.Empty<int>();
            private int _roofRevision = int.MinValue;
            private int _roofCells = -1;

            internal Rid Field;
            internal Rid Published;
            internal int Width { get; private set; }
            internal int Height { get; private set; }

            internal void Dispatch(RD device, PendingFrame frame, out int reachUploads, out int roofUploads)
            {
                reachUploads = 0;
                roofUploads = 0;
                EnsureShader(device);
                EnsureTarget(device, frame.FineWidth, frame.FineHeight);
                EnsureBuffers(device, frame);

                GpuParams parameters = Params(frame);
                Upload(device, _params, MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref parameters, 1)));
                Upload(device, _sources, MemoryMarshal.AsBytes(frame.Sources.AsSpan(0, frame.SourceCount)));
                Upload(device, _curves, MemoryMarshal.AsBytes(frame.Curves.AsSpan(0, CurveFloats(frame))));

                if (_roofRevision != frame.RoofRevision || _roofCells != frame.RoofCells)
                {
                    Upload(device, _roof, MemoryMarshal.AsBytes(frame.Roof.AsSpan(0, frame.RoofCells)));
                    _roofRevision = frame.RoofRevision;
                    _roofCells = frame.RoofCells;
                    roofUploads++;
                }

                if (_slotRevision.Length < frame.SourceCount)
                {
                    _slotRevision = new int[frame.SourceCount];
                    _slotSide = new int[frame.SourceCount];
                    Array.Fill(_slotRevision, int.MinValue);
                }

                for (int i = 0; i < frame.SourceCount; i++)
                {
                    int side = frame.MapSide[i];
                    if (_slotRevision[i] == frame.MapRevision[i] && _slotSide[i] == side) continue;
                    int start = i * frame.MapStride;
                    Upload(device, _reach, (uint)(start * sizeof(float)),
                        MemoryMarshal.AsBytes(frame.MapData.AsSpan(start, side * side)));
                    _slotRevision[i] = frame.MapRevision[i];
                    _slotSide[i] = side;
                    reachUploads++;
                }

                long list = device.ComputeListBegin();
                if (list == RD.InvalidId) throw new InvalidOperationException("GPU field compute list failed.");
                try
                {
                    device.ComputeListBindComputePipeline(list, _pipeline);
                    device.ComputeListBindUniformSet(list, _set, 0);
                    device.ComputeListDispatch(list,
                        (uint)((frame.FineWidth + WorkgroupSide - 1) / WorkgroupSide),
                        (uint)((frame.FineHeight + WorkgroupSide - 1) / WorkgroupSide), 1);
                }
                finally
                {
                    device.ComputeListEnd();
                }
            }

            private GpuParams Params(PendingFrame frame) => new()
            {
                AmbientRoof = new Vector4(frame.Ambient.X, frame.Ambient.Y, frame.Ambient.Z, frame.RoofShare),
                OriginX = (uint)frame.OriginX,
                OriginY = (uint)frame.OriginY,
                GridW = (uint)frame.GridW,
                GridH = (uint)frame.GridH,
                FineScale = (uint)frame.FineScale,
                FineWidth = (uint)frame.FineWidth,
                FineHeight = (uint)frame.FineHeight,
                SourceCount = (uint)frame.SourceCount,
                ReachStride = (uint)frame.MapStride,
                GridCells = (uint)frame.RoofCells,
            };

            private static int CurveFloats(PendingFrame frame)
            {
                int used = 0;
                for (int i = 0; i < frame.SourceCount; i++)
                {
                    uint length = frame.Sources[i].CustomLength;
                    if (length > 0) used = Math.Max(used, (int)frame.Sources[i].CustomOffset + (int)length);
                }

                return used;
            }

            private void EnsureShader(RD device)
            {
                if (Marshal.SizeOf<GpuSource>() != 64 || Marshal.SizeOf<GpuParams>() != 64)
                    throw new InvalidOperationException("GPU field CPU/shader layout mismatch.");
                if (_shader.IsValid) return;

                const RD.TextureUsageBits usage = RD.TextureUsageBits.StorageBit
                    | RD.TextureUsageBits.SamplingBit | RD.TextureUsageBits.CanCopyFromBit;
                if (!device.TextureIsFormatSupportedForUsage(RD.DataFormat.R8G8B8A8Unorm, usage))
                    throw new NotSupportedException("RGBA8 storage/sampling is unsupported.");

                using var source = new RDShaderSource { Language = RD.ShaderLanguage.Glsl, SourceCompute = ComputeGlsl };
                using RDShaderSpirV spirv = device.ShaderCompileSpirVFromSource(source, true);
                if (!string.IsNullOrEmpty(spirv.CompileErrorCompute))
                    throw new InvalidOperationException(spirv.CompileErrorCompute);
                _shader = device.ShaderCreateFromSpirV(spirv, "guo_canvas_light_field");
                Require(_shader, "compute shader");
                _pipeline = device.ComputePipelineCreate(_shader);
                Require(_pipeline, "compute pipeline");
            }

            private void EnsureTarget(RD device, int width, int height)
            {
                if (width <= 0 || height <= 0) throw new InvalidOperationException("Empty field target.");
                ulong maxSide = device.LimitGet(RD.Limit.MaxTextureSize2D);
                if ((ulong)width > maxSide || (ulong)height > maxSide)
                    throw new NotSupportedException("Field texture exceeds the device's 2D texture limit.");
                if (Field.IsValid && Width == width && Height == height) return;

                FreeSet(device);
                Rid previous = Field;
                Field = default;
                using var format = new RDTextureFormat
                {
                    Width = (uint)width,
                    Height = (uint)height,
                    Depth = 1,
                    ArrayLayers = 1,
                    Mipmaps = 1,
                    TextureType = RD.TextureType.Type2D,
                    Format = RD.DataFormat.R8G8B8A8Unorm,
                    Samples = RD.TextureSamples.Samples1,
                    UsageBits = RD.TextureUsageBits.StorageBit | RD.TextureUsageBits.SamplingBit
                        | RD.TextureUsageBits.CanCopyFromBit,
                };
                using var view = new RDTextureView();
                Field = device.TextureCreate(format, view, new Godot.Collections.Array<byte[]>());
                Require(Field, "field texture");
                // The wrapper owns the published texture; a replaced texture
                // that was never published is ours to free.
                if (previous.IsValid && previous != Published) device.FreeRid(previous);
                Width = width;
                Height = height;
            }

            private void EnsureBuffers(RD device, PendingFrame frame)
            {
                if (!_params.IsValid) _params = device.StorageBufferCreate(64);
                Require(_params, "params buffer");

                if (!_sources.IsValid || _sourceCapacity < frame.SourceCount)
                {
                    if (_sources.IsValid) device.FreeRid(_sources);
                    _sourceCapacity = Math.Max(RealtimeLightEffects.FrameLightCap, frame.SourceCount);
                    _sources = device.StorageBufferCreate((uint)(_sourceCapacity * 64));
                    Require(_sources, "source buffer");
                    FreeSet(device);
                }

                if (!_roof.IsValid || _roofCapacity < frame.RoofCells)
                {
                    if (_roof.IsValid) device.FreeRid(_roof);
                    _roofCapacity = Math.Max(192 * 192, frame.RoofCells);
                    _roof = device.StorageBufferCreate((uint)(_roofCapacity * sizeof(uint)));
                    Require(_roof, "roof buffer");
                    FreeSet(device);
                }

                int curveFloats = CurveFloats(frame);
                if (!_curves.IsValid || _curveCapacity < curveFloats)
                {
                    if (_curves.IsValid) device.FreeRid(_curves);
                    _curveCapacity = Math.Max(RealtimeLightEffects.FrameLightCap
                        * RealtimeLightProfiles.CurveSamples, curveFloats);
                    _curves = device.StorageBufferCreate((uint)(_curveCapacity * sizeof(float)));
                    Require(_curves, "curve buffer");
                    FreeSet(device);
                }

                long reachBytes = (long)frame.SourceCount * frame.MapStride * sizeof(float);
                if (reachBytes > MaxReachBytes)
                    throw new NotSupportedException($"field reach pack needs {reachBytes / (1024 * 1024)} MB");
                if (_reachStride != frame.MapStride || _reachCapacity < Math.Max(4u, (uint)reachBytes))
                {
                    if (_reach.IsValid) device.FreeRid(_reach);
                    _reachStride = frame.MapStride;
                    _reachCapacity = (uint)Math.Max(4L, reachBytes);
                    _reach = device.StorageBufferCreate(_reachCapacity);
                    Require(_reach, "reach buffer");
                    _slotRevision = Array.Empty<int>();
                    _slotSide = Array.Empty<int>();
                    FreeSet(device);
                }

                if (!_set.IsValid)
                {
                    using var paramsUniform = new RDUniform { UniformType = RD.UniformType.StorageBuffer, Binding = 0 };
                    paramsUniform.AddId(_params);
                    using var sourcesUniform = new RDUniform { UniformType = RD.UniformType.StorageBuffer, Binding = 1 };
                    sourcesUniform.AddId(_sources);
                    using var roofUniform = new RDUniform { UniformType = RD.UniformType.StorageBuffer, Binding = 2 };
                    roofUniform.AddId(_roof);
                    using var reachUniform = new RDUniform { UniformType = RD.UniformType.StorageBuffer, Binding = 3 };
                    reachUniform.AddId(_reach);
                    using var curvesUniform = new RDUniform { UniformType = RD.UniformType.StorageBuffer, Binding = 4 };
                    curvesUniform.AddId(_curves);
                    using var fieldUniform = new RDUniform { UniformType = RD.UniformType.Image, Binding = 5 };
                    fieldUniform.AddId(Field);
                    _set = device.UniformSetCreate(new Godot.Collections.Array<RDUniform>
                    {
                        paramsUniform, sourcesUniform, roofUniform, reachUniform, curvesUniform, fieldUniform,
                    }, _shader, 0);
                    Require(_set, "field uniform set");
                }
            }

            private static void Upload(RD device, Rid buffer, ReadOnlySpan<byte> bytes)
            {
                if (bytes.IsEmpty) return;
                if (device.BufferUpdate(buffer, 0, (uint)bytes.Length, bytes) != Error.Ok)
                    throw new InvalidOperationException("GPU field buffer upload failed.");
            }

            private static void Upload(RD device, Rid buffer, uint offset, ReadOnlySpan<byte> bytes)
            {
                if (bytes.IsEmpty) return;
                if (device.BufferUpdate(buffer, offset, (uint)bytes.Length, bytes) != Error.Ok)
                    throw new InvalidOperationException("GPU field reach upload failed.");
            }

            private void FreeSet(RD device)
            {
                if (_set.IsValid && device.UniformSetIsValid(_set)) device.FreeRid(_set);
                _set = default;
            }

            /// <summary>Drop a texture that never reached the wrapper (a failed resize).</summary>
            internal void AbandonUnpublished(RD device)
            {
                if (device != null && Field.IsValid && Field != Published) device.FreeRid(Field);
                Field = Published;
                Width = Height = 0;
            }

            internal void Free(RD device)
            {
                FreeSet(device);
                Free(device, ref _params);
                Free(device, ref _sources);
                Free(device, ref _roof);
                Free(device, ref _reach);
                Free(device, ref _curves);
                Free(device, ref _pipeline);
                Free(device, ref _shader);
                // Published is owned by the caller's Texture2Drd wrapper; only
                // an unpublished field is freed here.
                if (Field.IsValid && Field != Published) device.FreeRid(Field);
                Field = default;
                Published = default;
                _sourceCapacity = _roofCapacity = _curveCapacity = 0;
                _reachCapacity = 0;
                _reachStride = 0;
                _slotRevision = Array.Empty<int>();
                _slotSide = Array.Empty<int>();
                _roofRevision = int.MinValue;
                _roofCells = -1;
                Width = Height = 0;
            }

            private static void Free(RD device, ref Rid rid)
            {
                if (rid.IsValid) device.FreeRid(rid);
                rid = default;
            }

            private static void Require(Rid rid, string name)
            {
                if (!rid.IsValid) throw new InvalidOperationException("Could not create GPU field " + name + ".");
            }
        }

        /// <summary>Fixture path: compute one prepared field on a local device and read it back.</summary>
        internal static bool TryComputeOnDevice(RD device, PendingFrame frame, out byte[] rgba, out string error)
        {
            rgba = null;
            error = null;
            if (device == null || frame == null)
            {
                error = "no RenderingDevice";
                return false;
            }

            var state = new DeviceState();
            try
            {
                state.Dispatch(device, frame, out _, out _);
                device.Submit();
                device.Sync();
                if (!state.Field.IsValid) throw new InvalidOperationException("no field texture");
                rgba = device.TextureGetData(state.Field, 0);
                if (rgba == null || rgba.Length != frame.FineWidth * frame.FineHeight * 4)
                    throw new InvalidOperationException("field readback size mismatch");
                return true;
            }
            catch (Exception exception)
            {
                error = exception.Message;
                return false;
            }
            finally
            {
                try { state.Free(device); }
                catch (Exception) { }
            }
        }

        internal const string ComputeGlsl = """
            #version 450
            layout(local_size_x = 16, local_size_y = 16, local_size_z = 1) in;
            struct Source {
                vec4 xy_z_r;
                vec4 offset_origin;
                vec4 color_energy;
                uvec4 reach_curve; // side, curve, custom offset, custom length
            };
            layout(set = 0, binding = 0, std430) readonly buffer Params {
                vec4 ambient_roof;
                uvec4 grid;    // originX, originY, gridW, gridH
                uvec4 fine;    // fineScale, fineW, fineH, sourceCount
                uvec4 misc;    // reach stride, roof cells, 0, 0
            } P;
            layout(set = 0, binding = 1, std430) readonly buffer Sources { Source sources[]; };
            layout(set = 0, binding = 2, std430) readonly buffer Roof { uint roof[]; };
            layout(set = 0, binding = 3, std430) readonly buffer Reach { float reach[]; };
            layout(set = 0, binding = 4, std430) readonly buffer Curves { float curves[]; };
            layout(set = 0, binding = 5, rgba8) uniform writeonly image2D out_field;

            // RealtimeLightProfiles.Evaluate: 1 at t = 0, 0 at t >= 1.
            float falloff(uint curve, float t, int customOffset, int customLength) {
                if (t >= 1.0) return 0.0;
                if (t <= 0.0) return 1.0;
                if (curve == 0u) return 1.0 - t;
                if (curve == 2u) {
                    float w = 1.0 - t * t;
                    return w * w / (1.0 + 8.0 * t * t);
                }
                if (curve == 3u) return 1.0 - t * t;
                if (curve == 4u) {
                    if (t <= 0.6) return 1.0;
                    float k = 1.0 - (t - 0.6) / 0.4;
                    return k * k * (3.0 - 2.0 * k);
                }
                if (curve == 255u && customLength > 1 && customOffset >= 0) {
                    float f = t * float(customLength - 1);
                    int i = int(f);
                    if (i >= customLength - 1) return curves[customOffset + customLength - 1];
                    float a = curves[customOffset + i];
                    float b = curves[customOffset + i + 1];
                    return a + (b - a) * (f - float(i));
                }
                float k = 1.0 - t;
                return k * k * (3.0 - 2.0 * k);
            }

            // RealtimeLightField.Encode: the same 1/8192 table step and round.
            int encode(float v) {
                int index = int(clamp(v, 0.0, 8.0) * 1024.0 + 0.5);
                index = clamp(index, 0, 8192);
                float q = float(index) / 1024.0;
                return int(clamp(sqrt(q / 8.0) * 255.0 + 0.5, 0.0, 255.0));
            }

            void main() {
                ivec2 g = ivec2(gl_GlobalInvocationID.xy);
                int width = int(P.fine.y), height = int(P.fine.z);
                if (g.x >= width || g.y >= height) return;
                int f = int(P.fine.x);
                int gridW = int(P.grid.z);
                int tx = g.x / f, ty = g.y / f;
                uint roofBit = uint(0);
                if (P.misc.y > 0u) roofBit = roof[ty * gridW + tx];
                vec3 sum = P.ambient_roof.rgb * (roofBit != 0u ? P.ambient_roof.w : 1.0);
                uint stride = P.misc.x;
                uint count = P.fine.w;
                for (uint i = 0u; i < count; i++) {
                    Source s = sources[i];
                    int radius = int(s.xy_z_r.w + 0.5);
                    int r = radius + 1;
                    int side = int(s.reach_curve.x);
                    int gx0 = (int(s.xy_z_r.x) - r - int(P.grid.x)) * f;
                    int gy0 = (int(s.xy_z_r.y) - r - int(P.grid.y)) * f;
                    int ix = g.x - gx0, iy = g.y - gy0;
                    if (ix < 0 || iy < 0 || ix >= side || iy >= side) continue;
                    float v = reach[i * stride + uint(iy * side + ix)];
                    if (v <= 0.0) continue;
                    float px = s.xy_z_r.x - float(r) + (float(ix) + 0.5) / float(f);
                    float py = s.xy_z_r.y - float(r) + (float(iy) + 0.5) / float(f);
                    float dx = px - (s.offset_origin.z + s.offset_origin.x);
                    float dy = py - (s.offset_origin.w + s.offset_origin.y);
                    float fall = falloff(s.reach_curve.y, sqrt(dx * dx + dy * dy) / s.xy_z_r.w,
                        int(s.reach_curve.z), int(s.reach_curve.w));
                    if (fall <= 0.0) continue;
                    v *= fall * s.color_energy.w;
                    sum += s.color_energy.rgb * v;
                }
                imageStore(out_field, g, vec4(vec3(encode(sum.r), encode(sum.g), encode(sum.b)) / 255.0, 1.0));
            }
            """;
    }
}
