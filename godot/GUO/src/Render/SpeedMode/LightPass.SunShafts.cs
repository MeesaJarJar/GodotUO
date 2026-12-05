// SPDX-License-Identifier: BSD-2-Clause
using System;
using System.Runtime.InteropServices;
using Godot;
using GUO.Renderer.SpeedMode;
using RD = Godot.RenderingDevice;

namespace GUO.Renderer.DepthWorld;

// PORT DEVIATION (GUO): volumetric sun shafts.
//
// A world-space march along the sun direction over the structural sun depth
// (the real shadow map), drawn additively into the HDR light target after the
// lights. The projected sun mask was tried first and reads back empty, so this
// uses the same structural test that actually shadows the world.
internal sealed partial class OrderedWorldDevice
{
    [StructLayout(LayoutKind.Sequential)]
    private struct ShaftPush
    {
        internal Vector4 Screen;    // xy size
        internal Vector4 Direction; // xyz unit direction toward the sun, tile space
        internal Vector4 Params;    // strength, decay, steps, step length
        internal Vector4 Colour;    // sun tint
    }

    private Rid _shaftsShader, _shaftsPipeline, _shaftsSet0, _shaftsSet2;
    private Rid _shaftsBoundSurface, _shaftsBoundDepth, _shaftsBoundParameters;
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
            GUO.Renderer.Lights.LightFrameTrace.Note("sun shafts", "pipeline created");
        }
        catch (Exception e)
        {
            _shaftsFailed = true;
            GUO.Utility.Logging.Log.Error($"[shafts] sun shaft pass disabled: {e.Message}");
        }
    }

    /// <summary>Set 0: the surface G-buffer the march reads its world position from.</summary>
    private void BindShaftsSurface()
    {
        if (_shaftsBoundSurface == _surfaceColor && _shaftsSet0.IsValid) return;
        if (_shaftsSet0.IsValid) Free(ref _shaftsSet0);
        using var surface = SamplerUniform(
            new RDUniform { UniformType = RD.UniformType.SamplerWithTexture, Binding = 0 }, _surfaceColor);
        _shaftsSet0 = _rd.UniformSetCreate(new Godot.Collections.Array<RDUniform> { surface }, _shaftsShader, 0);
        Require(_shaftsSet0, "sun shafts surface set");
        _shaftsBoundSurface = _surfaceColor;
    }

    /// <summary>Set 2: the structural sun depth and its parameter block.</summary>
    private void BindShaftsShadow(SpeedLightFrame frame)
    {
        Rid structuralDepth = frame.StructuralSunDepth.IsValid ? frame.StructuralSunDepth : _surfaceColor;
        if (!_speedEmptyStructuralParameters.IsValid)
        {
            _speedEmptyStructuralParameters = _rd.StorageBufferCreate(132, new byte[132]);
            Require(_speedEmptyStructuralParameters, "empty structural parameters");
        }
        Rid parameters = frame.StructuralSunParameters.IsValid
            ? frame.StructuralSunParameters
            : _speedEmptyStructuralParameters;
        if (_shaftsSet2.IsValid && _shaftsBoundDepth == structuralDepth
            && _shaftsBoundParameters == parameters) return;
        if (_shaftsSet2.IsValid) Free(ref _shaftsSet2);

        // The set must declare every binding the light shader's set 2 does, even
        // the ones the march never reads, or the layout does not match.
        Rid polar = frame.LampShadowAtlas.IsValid ? frame.LampShadowAtlas : _surfaceColor;
        Rid sun = frame.SunMask.IsValid ? frame.SunMask : _surfaceColor;
        Rid lampDepth = frame.StructuralLampDepth.IsValid ? frame.StructuralLampDepth : _surfaceColor;
        Rid lampParameters = frame.StructuralLampParameters.IsValid
            ? frame.StructuralLampParameters
            : _speedEmptyStructuralParameters;
        using var a = SamplerUniform(new RDUniform { UniformType = RD.UniformType.SamplerWithTexture, Binding = 0 }, polar);
        using var b = SamplerUniform(new RDUniform { UniformType = RD.UniformType.SamplerWithTexture, Binding = 1 }, sun);
        using var c = SamplerUniform(new RDUniform { UniformType = RD.UniformType.SamplerWithTexture, Binding = 2 }, _surfaceColor);
        using var d = SamplerUniform(new RDUniform { UniformType = RD.UniformType.SamplerWithTexture, Binding = 3 }, structuralDepth);
        using var e = new RDUniform { UniformType = RD.UniformType.StorageBuffer, Binding = 4 };
        e.AddId(parameters);
        using var f = SamplerUniform(new RDUniform { UniformType = RD.UniformType.SamplerWithTexture, Binding = 5 }, lampDepth);
        using var g = new RDUniform { UniformType = RD.UniformType.StorageBuffer, Binding = 6 };
        g.AddId(lampParameters);
        _shaftsSet2 = _rd.UniformSetCreate(
            new Godot.Collections.Array<RDUniform> { a, b, c, d, e, f, g }, _shaftsShader, 2);
        Require(_shaftsSet2, "sun shafts shadow set");
        _shaftsBoundDepth = structuralDepth;
        _shaftsBoundParameters = parameters;
    }

    /// <summary>Draws the shaft pass into the light target already open in the list.</summary>
    private bool DrawSunShafts(long list, SpeedLightFrame frame)
    {
        if (_shaftsFailed) return false;
        if (!frame.StructuralSunDepth.IsValid) return false;
        if (frame.SunShadowStrength <= 0.01f) return false;
        float shafts = Math.Clamp(Configuration.ProfileManager.CurrentProfile?.LightShafts ?? 0, 0, 100) * 0.01f;
        if (shafts <= 0.001f) return false;
        Vector3 dir = frame.SunDirection3;
        if (dir.LengthSquared() < 1e-6f) return false;

        EnsureSunShaftsRT();
        if (_shaftsFailed || !_shaftsPipeline.IsValid) return false;
        BindShaftsSurface();
        BindShaftsShadow(frame);

        var push = new ShaftPush
        {
            Screen = new Vector4(Size.X, Size.Y, 0, 0),
            Direction = new Vector4(dir.X, dir.Y, dir.Z, 0),
            // 40 steps of half a tile: 20 tiles of air, enough to cross a street
            // and reach past a roof without marching the whole map.
            Params = new Vector4(shafts * 0.9f * Math.Clamp(frame.SunShadowStrength, 0f, 1f), 0.9f, 40f, 0.5f),
            Colour = new Vector4(frame.SunColour.X, frame.SunColour.Y, frame.SunColour.Z, 1f),
        };
        _rd.DrawListBindRenderPipeline(list, _shaftsPipeline);
        _rd.DrawListBindUniformSet(list, _shaftsSet0, 0);
        _rd.DrawListBindUniformSet(list, _shaftsSet2, 2);
        _rd.DrawListSetPushConstant(list, MemoryMarshal.AsBytes(new ReadOnlySpan<ShaftPush>(in push)), 64);
        _rd.DrawListDraw(list, false, 1, 3);
        return true;
    }
}
