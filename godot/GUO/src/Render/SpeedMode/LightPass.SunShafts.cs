// SPDX-License-Identifier: BSD-2-Clause
using System;
using System.Runtime.InteropServices;
using Godot;
using GUO.Renderer.SpeedMode;
using RD = Godot.RenderingDevice;

namespace GUO.Renderer.DepthWorld;

// PORT DEVIATION (GUO): volumetric sun shafts.
//
// A screen-space march over the projected sun occlusion mask, drawn additively
// into the HDR light target after the lights. The mask is real projected
// geometry, so a shaft is occluded by walls and only appears where the ray
// passes a gap (a window, a doorway, the sky between two buildings).
internal sealed partial class OrderedWorldDevice
{
    [StructLayout(LayoutKind.Sequential)]
    private struct ShaftPush
    {
        internal Vector4 Screen;   // xy size, zw unit screen direction toward the sun
        internal Vector4 Params;   // strength, decay, steps, step length
        internal Vector4 Colour;   // sun tint
    }

    private Rid _shaftsShader, _shaftsPipeline, _shaftsSampler, _shaftsSet;
    private Rid _shaftsMask;
    private bool _shaftsFailed;


    private void EnsureSunShaftsRT()
    {
        if (_shaftsPipeline.IsValid || _shaftsFailed) return;
        try
        {
            _shaftsShader = SpeedProgramRT("sun_shafts_vertex.glsl.txt", "sun_shafts_fragment.glsl.txt");
            using var raster = new RDPipelineRasterizationState { CullMode = RD.PolygonCullMode.Disabled };
            using var samples = new RDPipelineMultisampleState();
            using var depth = new RDPipelineDepthStencilState();
            using var attachment = new RDPipelineColorBlendStateAttachment
            {
                EnableBlend = true,
                SrcColorBlendFactor = RD.BlendFactor.One,
                DstColorBlendFactor = RD.BlendFactor.One,
                SrcAlphaBlendFactor = RD.BlendFactor.One,
                DstAlphaBlendFactor = RD.BlendFactor.One,
                WriteR = true, WriteG = true, WriteB = true, WriteA = true,
            };
            using var blend = new RDPipelineColorBlendState
            {
                Attachments = new Godot.Collections.Array<RDPipelineColorBlendStateAttachment> { attachment },
            };
            _shaftsPipeline = _rd.RenderPipelineCreate(_shaftsShader, _rd.FramebufferGetFormat(_speedLightFramebuffer),
                RD.InvalidId, RD.RenderPrimitive.Triangles, raster, samples, depth, blend);
            Require(_shaftsPipeline, "sun shafts pipeline");

            using var sampler = new RDSamplerState
            {
                MinFilter = RD.SamplerFilter.Nearest,
                MagFilter = RD.SamplerFilter.Nearest,
                RepeatU = RD.SamplerRepeatMode.ClampToEdge,
                RepeatV = RD.SamplerRepeatMode.ClampToEdge,
            };
            _shaftsSampler = _rd.SamplerCreate(sampler);
            Require(_shaftsSampler, "sun shafts sampler");
            GUO.Renderer.Lights.LightFrameTrace.Note("sun shafts", "pipeline created");
        }
        catch (Exception e)
        {
            _shaftsFailed = true;
            GUO.Utility.Logging.Log.Error($"[shafts] sun shaft pass disabled: {e.Message}");
        }
    }

    private void BindSunShaftsSet(Rid mask)
    {
        if (mask == _shaftsMask && _shaftsSet.IsValid) return;
        if (_shaftsSet.IsValid) Free(ref _shaftsSet);
        using var uniform = new RDUniform { UniformType = RD.UniformType.SamplerWithTexture, Binding = 0 };
        uniform.AddId(_shaftsSampler);
        uniform.AddId(mask);
        _shaftsSet = _rd.UniformSetCreate(new Godot.Collections.Array<RDUniform> { uniform }, _shaftsShader, 0);
        Require(_shaftsSet, "sun shafts set");
        _shaftsMask = mask;
    }

    /// <summary>
    /// Draws the shaft pass into the light target that is already open in the
    /// list. Returns false when there is nothing to draw this frame.
    /// </summary>
    private bool DrawSunShafts(long list, SpeedLightFrame frame)
    {
        if (_shaftsFailed || !frame.SunMask.IsValid) return false;
        if (frame.SunShadowStrength <= 0.01f) return false;
        float shafts = Math.Clamp(Configuration.ProfileManager.CurrentProfile?.LightShafts ?? 0, 0, 100) * 0.01f;
        if (shafts <= 0.001f) return false;
        Vector2 dir = frame.SunScreenDirection;
        if (dir.LengthSquared() < 1e-6f) return false;

        EnsureSunShaftsRT();
        if (_shaftsFailed || !_shaftsPipeline.IsValid) return false;


        BindSunShaftsSet(frame.SunMask);

        // 48 steps of 6 target pixels covers ~290 px of air: enough to cross a
        // street at the default zoom without marching the whole screen.
        var push = new ShaftPush
        {
            Screen = new Vector4(Size.X, Size.Y, dir.X, dir.Y),
            Params = new Vector4(shafts * 0.35f, 0.97f, 64f, 5f),
            Colour = new Vector4(frame.SunColour.X, frame.SunColour.Y, frame.SunColour.Z, 1f),
        };
        _rd.DrawListBindRenderPipeline(list, _shaftsPipeline);
        _rd.DrawListBindUniformSet(list, _shaftsSet, 0);
        _rd.DrawListSetPushConstant(list, MemoryMarshal.AsBytes(new ReadOnlySpan<ShaftPush>(in push)), 48);
        _rd.DrawListDraw(list, false, 1, 3);
        return true;
    }
}
