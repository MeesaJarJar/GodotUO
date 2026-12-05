// SPDX-License-Identifier: BSD-2-Clause
#if GUO_LABS
using System;
using System.Collections.Generic;
using System.IO;
using Godot;
using GUO.Configuration;
using GUO.Renderer;

namespace GUO.Labs.ProceduralTerrain;

/// <summary>
/// Visual probe for the texture-free procedural terrain shader. It draws a
/// 3x2 material grid into an offscreen SubViewport, saves a PNG, prints the
/// path and quits. It needs no UO install, shard, model or sidecar.
///
/// Godot's --headless display driver cannot rasterize (FramePostDraw never
/// fires). When this scene starts headless the probe re-executes itself with
/// the Windows/mobile renderer and the same command line contract, so the
/// documented headless invocation still produces the PNG. The child is marked
/// with --guo-capture-child so it can never recurse.
/// </summary>
public partial class ProceduralTerrainProbe : Node
{
    private const string ScenePath = "res://src/Labs/ProceduralTerrain/ProceduralTerrainProbe.tscn";
    private const string ShaderPath = "res://src/Labs/ProceduralTerrain/terrain_materials.gdshader";
    private const string ChildFlag = "--guo-capture-child";
    private const int Width = 1024;
    private const int Height = 768;

    private static readonly string[] MaterialNames =
    {
        "GRASS", "DIRT", "SAND", "COBBLESTONE", "FARM ROWS", "ROCK",
    };

    private static readonly string[] MaterialNotes =
    {
        "clump + blade canopy", "clods, pebbles, straw", "wind ripples + grain",
        "voronoi cobbles + mortar", "furrows + crop clumps", "fractures + moss",
    };

    public override async void _Ready()
    {
        string output = OutputPath();
        bool child = Array.IndexOf(OS.GetCmdlineUserArgs(), ChildFlag) >= 0;

        // The lab's logic proof needs no display: the off state, the shader
        // load, the classifier, a synthetic MeshLayer's CUSTOM0.w and the
        // batcher hook are all checked before the capture path starts.
        if (!child && !VerifyLandLab())
        {
            GetTree().Quit(1);
            return;
        }

        if (DisplayServer.GetName() == "headless" && !child)
        {
            RelaunchWindowed(output);
            return;
        }

        try
        {
            await RenderAsync(output);
        }
        catch (Exception ex)
        {
            GD.PrintErr("[procedural-terrain] FAIL: " + ex);
            GetTree().Quit(1);
        }
    }

    private async System.Threading.Tasks.Task RenderAsync(string output)
    {
        GD.Print($"[procedural-terrain] display={DisplayServer.GetName()} " +
            $"renderer={RenderingServer.GetVideoAdapterName()}");

        var viewport = new SubViewport
        {
            Size = new Vector2I(Width, Height),
            RenderTargetUpdateMode = SubViewport.UpdateMode.Always,
            TransparentBg = false,
            RenderTargetClearMode = SubViewport.ClearMode.Always,
            Msaa2D = Viewport.Msaa.Msaa4X,
        };
        AddChild(viewport);

        Shader shader = GD.Load<Shader>(ShaderPath);
        if (shader == null)
        {
            throw new InvalidOperationException("could not load " + ShaderPath);
        }

        var material = new ShaderMaterial { Shader = shader };
        material.SetShaderParameter("material_grid", new Vector2(3.0f, 2.0f));
        material.SetShaderParameter("single_material", -1);
        material.SetShaderParameter("world_scale", 1.6f);
        material.SetShaderParameter("world_offset", Vector2.Zero);
        material.SetShaderParameter("light_direction", new Vector3(-0.55f, -0.62f, 0.60f).Normalized());
        material.SetShaderParameter("light_color", new Color(1.00f, 0.95f, 0.86f));
        material.SetShaderParameter("light_energy", 1.25f);
        material.SetShaderParameter("sky_color", new Color(0.46f, 0.57f, 0.72f));
        material.SetShaderParameter("ground_color", new Color(0.19f, 0.16f, 0.12f));
        material.SetShaderParameter("normal_strength", 0.72f);
        material.SetShaderParameter("exposure", 1.15f);
        material.SetShaderParameter("moisture_bias", 0.0f);
        material.SetShaderParameter("detail", 1.0f);

        var rect = new ColorRect
        {
            Color = Colors.White,
            Position = Vector2.Zero,
            Size = new Vector2(Width, Height),
            MouseFilter = Control.MouseFilterEnum.Ignore,
            Material = material,
        };
        viewport.AddChild(rect);

        AddLabels(viewport);

        for (int i = 0; i < 10; i++)
        {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }

        await ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);

        Texture2D texture = viewport.GetTexture();
        if (texture == null)
        {
            throw new InvalidOperationException("SubViewport has no texture");
        }

        using Image image = texture.GetImage();
        if (image == null || image.GetWidth() != Width || image.GetHeight() != Height)
        {
            throw new InvalidOperationException("SubViewport returned an invalid image");
        }

        Stats stats = Measure(image);
        if (stats.StdDev < 0.01 || stats.Colors < 64)
        {
            throw new InvalidOperationException(
                $"image looks blank (stddev={stats.StdDev:0.0000}, colours={stats.Colors})");
        }

        string directory = Path.GetDirectoryName(Path.GetFullPath(output));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        Error save = image.SavePng(output);
        if (save != Error.Ok)
        {
            throw new InvalidOperationException($"SavePng failed: {save}");
        }

        PrintStats("capture", output, stats);
        GD.Print($"[procedural-terrain] PASS path={output} size={Width}x{Height} " +
            $"mean={stats.Mean:0.000} stddev={stats.StdDev:0.000} colours={stats.Colors}");
        GetTree().Quit(0);
    }

    private static void AddLabels(SubViewport viewport)
    {
        float cellWidth = Width / 3.0f;
        float cellHeight = Height / 2.0f;

        for (int i = 0; i < 6; i++)
        {
            float x = (i % 3) * cellWidth;
            float y = (i / 3) * cellHeight;

            var label = new Label
            {
                Text = $"{i + 1:00}  {MaterialNames[i]}",
                Position = new Vector2(x + 18.0f, y + 14.0f),
                Size = new Vector2(cellWidth - 36.0f, 26.0f),
                MouseFilter = Control.MouseFilterEnum.Ignore,
                LabelSettings = new LabelSettings
                {
                    FontSize = 16,
                    FontColor = new Color(0.94f, 0.92f, 0.86f, 0.90f),
                    OutlineSize = 4,
                    OutlineColor = new Color(0.0f, 0.0f, 0.0f, 0.62f),
                },
            };
            viewport.AddChild(label);

            var note = new Label
            {
                Text = MaterialNotes[i],
                Position = new Vector2(x + 18.0f, y + 38.0f),
                Size = new Vector2(cellWidth - 36.0f, 20.0f),
                MouseFilter = Control.MouseFilterEnum.Ignore,
                LabelSettings = new LabelSettings
                {
                    FontSize = 11,
                    FontColor = new Color(0.90f, 0.88f, 0.82f, 0.72f),
                    OutlineSize = 3,
                    OutlineColor = new Color(0.0f, 0.0f, 0.0f, 0.55f),
                },
            };
            viewport.AddChild(note);
        }
    }

    private void RelaunchWindowed(string output)
    {
        GD.Print("[procedural-terrain] headless display cannot rasterize; " +
            "relaunching the same scene with the mobile renderer for capture");

        string project = ProjectSettings.GlobalizePath("res://");
        string executable = OS.GetExecutablePath();
        string[] args =
        {
            "--path", project,
            "--rendering-method", "mobile",
            "--resolution", $"{Width}x{Height}",
            "--position", "40,40",
            "--quit-after", "900",
            ScenePath,
            "--", ChildFlag,
        };

        var childOutput = new Godot.Collections.Array();
        int exitCode = OS.Execute(executable, args, childOutput, true);
        foreach (Variant line in childOutput)
        {
            string text = line.AsString();
            if (!string.IsNullOrWhiteSpace(text))
            {
                GD.Print("[capture] " + text.TrimEnd());
            }
        }

        if (!File.Exists(output))
        {
            GD.PrintErr($"[procedural-terrain] FAIL: capture child exited {exitCode} " +
                $"without writing {output}");
            GetTree().Quit(1);
            return;
        }

        using Image image = Image.LoadFromFile(output);
        if (image == null)
        {
            GD.PrintErr("[procedural-terrain] FAIL: could not load " + output);
            GetTree().Quit(1);
            return;
        }

        Stats stats = Measure(image);
        PrintStats("capture", output, stats);
        bool pass = image.GetWidth() == Width && image.GetHeight() == Height &&
            stats.StdDev >= 0.01 && stats.Colors >= 64;
        if (!pass)
        {
            GD.PrintErr($"[procedural-terrain] FAIL: blank or wrong image " +
                $"({image.GetWidth()}x{image.GetHeight()}, stddev={stats.StdDev:0.0000}, " +
                $"colours={stats.Colors})");
            GetTree().Quit(1);
            return;
        }

        GD.Print($"[procedural-terrain] PASS path={output} " +
            $"size={image.GetWidth()}x{image.GetHeight()} mean={stats.Mean:0.000} " +
            $"stddev={stats.StdDev:0.000} colours={stats.Colors} child_exit={exitCode}");
        GetTree().Quit(0);
    }

    private bool VerifyLandLab()
    {
        int failures = 0;

        void Check(string what, bool ok)
        {
            GD.Print($"[procedural-land] {(ok ? "ok  " : "FAIL")} {what}");
            if (!ok)
            {
                failures++;
            }
        }

        Check("lab is off by default", !ProceduralTerrainLab.Enabled);

        Shader shader = GD.Load<Shader>(ProceduralTerrainLab.ShaderPath);
        Check("procedural_land.gdshader loads", shader != null);

        Check("grass 0x0003 -> 0", ProceduralLandMaterials.Classify(0x0003) == 0);
        Check("dirt 0x0071 -> 1", ProceduralLandMaterials.Classify(0x0071) == 1);
        Check("sand 0x0016 -> 2", ProceduralLandMaterials.Classify(0x0016) == 2);
        Check("stone 0x022C -> 3", ProceduralLandMaterials.Classify(0x022C) == 3);
        Check("forest 0x00AC -> 0", ProceduralLandMaterials.Classify(0x00AC) == 0);
        Check("moss 0x3DEB -> 0", ProceduralLandMaterials.Classify(0x3DEB) == 0);
        Check("snow 0x011A -> 5", ProceduralLandMaterials.Classify(0x011A) == 5);
        Check("water 0x00A8 -> 255", ProceduralLandMaterials.Classify(0x00A8) == 255);
        Check("transition 0x0033 -> 255", ProceduralLandMaterials.Classify(0x0033) == 255);
        Check("unknown 0x0001 -> 255", ProceduralLandMaterials.Classify(0x0001) == 255);
        Check("flat grass id has no stretched bit",
            ProceduralLandMaterials.MaterialIdFor(0x0003, false) == 0);
        Check("stretched grass id is 16",
            ProceduralLandMaterials.MaterialIdFor(0x0003, true) == 16);
        Check("stretched water stays native 255",
            ProceduralLandMaterials.MaterialIdFor(0x00A8, true) == 255);

        var material = new ShaderMaterial { Shader = shader };
        material.SetShaderParameter("world_scale", ProceduralTerrainLab.DefaultWorldScale);
        Check("material creates and stores world_scale",
            Math.Abs((float)material.GetShaderParameter("world_scale")
                - ProceduralTerrainLab.DefaultWorldScale) < 1e-6f);

        using var image = Image.CreateEmpty(2, 2, false, Image.Format.Rgba8);
        image.SetPixel(0, 0, Colors.White);
        Texture2D texel = ImageTexture.CreateFromImage(image);

        var layer = new MeshLayer();
        layer.EnsureCapacity(1);
        layer.Count = 1;
        layer.WriteQuadAt(0, texel, new GUO.Compat.Rectangle(0, 0, 2, 2), 0, 0,
            ShaderHueTranslator.GetHueVector(0), 0f);
        // Raw 18 = material 2 with the stretched bit (16) set.
        layer.Vertices[0].MaterialId = 18f;
        layer.Vertices[0].NeighborMaterials = new Vector4(1f, 3f, 255f, 255f);
        Check("synthetic MeshQuad carries MaterialId",
            Math.Abs(layer.Vertices[0].MaterialId - 18f) < 1e-6f);

        layer.ResetVisibility();
        layer.SetVisible(0, 0xFF);
        layer.BuildVisibleIndices();

        ArrayMesh mesh = layer.GetRunMesh(0);
        float[] custom = mesh == null
            ? null
            : mesh.SurfaceGetArrays(0)[(int)Mesh.ArrayType.Custom0].AsFloat32Array();
        float[] custom1 = mesh == null
            ? null
            : mesh.SurfaceGetArrays(0)[(int)Mesh.ArrayType.Custom1].AsFloat32Array();
        Check("MeshLayer writes CUSTOM0.w (material id + stretched bit)",
            custom != null && custom.Length >= 4 && Math.Abs(custom[3] - 18f) < 1e-6f);
        Check("material id masks to 2", custom != null && ((int)custom[3] & 15) == 2);
        Check("stretched bit is 16", custom != null && ((int)custom[3] & 16) != 0);
        Check("MeshLayer writes CUSTOM1 neighbours + local UV",
            custom1 != null && custom1.Length >= 8 &&
            Math.Abs(custom1[0] - 769f) < 1e-6f &&
            Math.Abs(custom1[1] - 65535f) < 1e-6f &&
            Math.Abs(custom1[2]) < 1e-6f &&
            Math.Abs(custom1[3]) < 1e-6f &&
            Math.Abs(custom1[4] - 769f) < 1e-6f &&
            Math.Abs(custom1[6] - 1f) < 1e-6f &&
            Math.Abs(custom1[7]) < 1e-6f);

        var viewport = new SubViewport
        {
            Name = "ProceduralLandLogicViewport",
            Size = new Vector2I(8, 8),
            RenderTargetUpdateMode = SubViewport.UpdateMode.Disabled,
        };
        AddChild(viewport);
        var host = new Node2D { Name = "ProceduralLandLogicHost" };
        viewport.AddChild(host);

        var batcher = new UltimaBatcher2D(host.GetCanvasItem());
        Shader nativeMeshShader = batcher.MeshShader;
        ProceduralTerrainLab.BatcherOverride = batcher;
        Check("batcher exposes its mesh material",
            batcher.MeshMaterial != null && nativeMeshShader != null);

        layer.Dispose();
        material.Dispose();

        Check("MaterialFor is null while the lab is off",
            ProceduralTerrainLab.MaterialFor(0x0003) == null);

        bool oldMerged = MergedLand.Enabled;
        bool oldArray = MergedLand.Array;
        bool oldOrdered = MergedLand.Ordered;
        bool oldCover = UltimaBatcher2D.MergedCover;
        MergedLand.Enabled = true;
        MergedLand.Array = true;
        MergedLand.Ordered = true;
        UltimaBatcher2D.MergedCover = true;

        ProceduralTerrainLab.Command(null, new[] { "uoplandshader", "on" });
        ShaderMaterial looseGrass = ProceduralTerrainLab.MaterialFor(0x0003);
        Check("command on adopts the batcher mesh material",
            ProceduralTerrainLab.Enabled && ProceduralTerrainLab.Material != null &&
            ReferenceEquals(ProceduralTerrainLab.Material, batcher.MeshMaterial));
        Check("lab leaves the legacy LandMaterial null", batcher.LandMaterial == null);
        Check("mesh material carries procedural_land.gdshader",
            batcher.MeshMaterial.Shader == shader);
        Check("loose materials are created",
            looseGrass != null);
        Check("merged land/array/cover forced off",
            !MergedLand.Enabled && !MergedLand.Array && !UltimaBatcher2D.MergedCover);

        // An external perf toggle tries to turn merged land back on.
        MergedLand.Enabled = true;
        MergedLand.Array = true;
        UltimaBatcher2D.MergedCover = true;
        ProceduralTerrainLab.Pump(null);
        Check("pump re-forces merged land/array/cover off",
            !MergedLand.Enabled && !MergedLand.Array && !UltimaBatcher2D.MergedCover);
        Check("main material uses CUSTOM0 (forced_material -1)",
            (int)ProceduralTerrainLab.Material.GetShaderParameter("forced_material") == -1);
        Check("loose grass forces material 0",
            looseGrass != null &&
            (int)looseGrass.GetShaderParameter("forced_material") == 0);
        Check("loose water stays native (null)",
            ProceduralTerrainLab.MaterialFor(0x00A8) == null);

        ProceduralTerrainLab.Command(null, new[] { "uoplandshader", "debug" });
        Check("debug toggles on main and loose materials",
            ProceduralTerrainLab.DebugMaterials &&
            looseGrass != null &&
            looseGrass.GetShaderParameter("debug_materials").AsBool());

        ProceduralTerrainLab.Command(null, new[] { "uoplandshader", "debug" });
        Check("debug toggles off", !ProceduralTerrainLab.DebugMaterials);

        ProceduralTerrainLab.Command(null, new[] { "uoplandshader", "scale", "2.0" });
        Check("scale sets world_scale",
            Math.Abs(ProceduralTerrainLab.WorldScale - 2.0f) < 1e-6f);
        Check("scale reaches the loose material",
            Math.Abs((float)looseGrass.GetShaderParameter("world_scale") - 2.0f) < 1e-6f);

        ProceduralTerrainLab.Command(null, new[]
        {
            "uoplandshader", "scale",
            ProceduralTerrainLab.DefaultWorldScale.ToString(
                "0.###", System.Globalization.CultureInfo.InvariantCulture),
        });
        Check("default world_scale restored",
            Math.Abs(ProceduralTerrainLab.WorldScale
                - ProceduralTerrainLab.DefaultWorldScale) < 1e-6f);

        ProceduralTerrainLab.Command(null, new[]
        {
            "uoplandshader", "transition", "0.25",
        });
        Check("transition band reaches the main material",
            ProceduralTerrainLab.TransitionsEnabled &&
            Math.Abs(ProceduralTerrainLab.TransitionBand - 0.25f) < 1e-6f &&
            ProceduralTerrainLab.Material.GetShaderParameter("transitions_enabled").AsBool() &&
            Math.Abs(ProceduralTerrainLab.Material.GetShaderParameter("transition_band")
                .AsSingle() - 0.25f) < 1e-6f);
        Check("loose materials stay hard-edged",
            !looseGrass.GetShaderParameter("transitions_enabled").AsBool());

        ProceduralTerrainLab.Command(null, new[]
        {
            "uoplandshader", "transition", "off",
        });
        Check("transition off reaches the main material",
            !ProceduralTerrainLab.TransitionsEnabled &&
            !ProceduralTerrainLab.Material.GetShaderParameter("transitions_enabled").AsBool());
        ProceduralTerrainLab.Command(null, new[]
        {
            "uoplandshader", "transition", "on",
        });
        Check("transition on restores", ProceduralTerrainLab.TransitionsEnabled);
        ProceduralTerrainLab.Command(null, new[]
        {
            "uoplandshader", "transition", "0.18",
        });

        void Tune(string command, string uniform, float value, Func<float> read)
        {
            ProceduralTerrainLab.Command(null, new[]
            {
                "uoplandshader", command,
                value.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),
            });
            Check($"{command} tuning reaches the main material",
                Math.Abs(read() - value) < 1e-6f &&
                Math.Abs(ProceduralTerrainLab.Material.GetShaderParameter(uniform)
                    .AsSingle() - value) < 1e-6f);
        }

        Tune("exposure", "exposure", 2.0f, () => ProceduralTerrainLab.Exposure);
        Tune("light", "light_energy", 2.0f, () => ProceduralTerrainLab.LightEnergy);
        Tune("detail", "detail", 1.5f, () => ProceduralTerrainLab.Detail);
        Tune("normal", "normal_strength", 1.5f, () => ProceduralTerrainLab.NormalStrength);
        Tune("moisture", "moisture_bias", 0.5f, () => ProceduralTerrainLab.MoistureBias);
        Tune("roughness", "roughness_scale", 1.5f, () => ProceduralTerrainLab.RoughnessScale);
        Tune("specular", "specular_scale", 2.0f, () => ProceduralTerrainLab.SpecularScale);
        Tune("height", "height_strength", 1.5f, () => ProceduralTerrainLab.HeightStrength);
        Tune("gamelight", "game_light_mix", 0.5f, () => ProceduralTerrainLab.GameLightMix);
        Check("tuning reaches a loose material",
            Math.Abs(looseGrass.GetShaderParameter("roughness_scale").AsSingle()
                - 1.5f) < 1e-6f);

        var lightProfile = new Profile
        {
            SpeedModeAmbientBrightness = 150,
            UseCustomLightLevel = true,
            LightLevel = 30,
            LightLevelType = 0,
            SunAngleOverride = true,
            SunAzimuth = 90,
            SunAltitude = 30,
        };
        ProceduralTerrainLab.RefreshLighting(null, lightProfile, force: true);
        Vector3 sunDir = ProceduralTerrainLab.LightDirection;
        Check("live sun/moon reaches the main material",
            Math.Abs(ProceduralTerrainLab.Material
                .GetShaderParameter("sun_moon_brightness").AsSingle() - 1.5f) < 1e-6f);
        Check("live classic light reaches the main material",
            Math.Abs(ProceduralTerrainLab.Material
                .GetShaderParameter("classic_light").AsSingle() - 0.0625f) < 1e-6f);
        Check("live sun angle uses FromAngles convention",
            Math.Abs(sunDir.X) < 1e-5f &&
            Math.Abs(sunDir.Y + 0.8660254f) < 1e-5f &&
            Math.Abs(sunDir.Z - 0.5f) < 1e-5f &&
            ProceduralTerrainLab.SunAngleText() == "90/30");
        Check("live lighting reaches a loose material",
            Math.Abs(looseGrass.GetShaderParameter("sun_moon_brightness").AsSingle()
                - 1.5f) < 1e-6f &&
            Math.Abs(looseGrass.GetShaderParameter("classic_light").AsSingle()
                - 0.0625f) < 1e-6f);

        lightProfile.SpeedModeAmbientBrightness = 50;
        lightProfile.UseCustomLightLevel = false;
        lightProfile.SunAngleOverride = false;
        ProceduralTerrainLab.RefreshLighting(null, lightProfile, force: true);
        Check("lighting resets with the profile",
            Math.Abs(ProceduralTerrainLab.Material
                .GetShaderParameter("sun_moon_brightness").AsSingle() - 0.5f) < 1e-6f &&
            Math.Abs(ProceduralTerrainLab.Material
                .GetShaderParameter("classic_light").AsSingle() - 1.0f) < 1e-6f &&
            ProceduralTerrainLab.LightDirection.DistanceTo(
                ProceduralTerrainLab.DefaultLightDirection) < 1e-6f &&
            ProceduralTerrainLab.SunAngleText() == "default");

        ProceduralTerrainLab.Command(null, new[] { "uoplandshader", "off" });
        Check("command off clears the lab and loose materials",
            !ProceduralTerrainLab.Enabled && ProceduralTerrainLab.Material == null &&
            ProceduralTerrainLab.MaterialFor(0x0003) == null);
        Check("disable restores the original mesh shader",
            batcher.MeshMaterial.Shader == nativeMeshShader &&
            batcher.LandMaterial == null);
        Check("merged land/array/cover restored",
            MergedLand.Enabled && MergedLand.Array && MergedLand.Ordered &&
            UltimaBatcher2D.MergedCover);

        MergedLand.Enabled = oldMerged;
        MergedLand.Array = oldArray;
        MergedLand.Ordered = oldOrdered;
        UltimaBatcher2D.MergedCover = oldCover;

        ProceduralTerrainLab.BatcherOverride = null;
        batcher.Dispose();
        viewport.QueueFree();

        if (failures == 0)
        {
            GD.Print("[procedural-land] PASS off-state, shader load, classifier, " +
                "CUSTOM0.w/CUSTOM1, shared mesh material hook, loose materials, debug, " +
                "scale, lighting, tuning, merged flags");
            return true;
        }

        GD.PrintErr($"[procedural-land] FAIL {failures} check(s)");
        return false;
    }

    private static string OutputPath()
    {
        string configured = System.Environment.GetEnvironmentVariable("GUO_PROCEDURAL_TERRAIN_PROBE");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return Path.GetFullPath(configured);
        }

        string project = ProjectSettings.GlobalizePath("res://");
        return Path.GetFullPath(Path.Combine(project, "..", "..", "build",
            "procedural_terrain_probe.png"));
    }

    private static Stats Measure(Image image)
    {
        var stats = new Stats();
        int width = image.GetWidth();
        int height = image.GetHeight();
        int step = 4;
        var colors = new HashSet<int>();
        double sum = 0.0;
        double sumSq = 0.0;
        int count = 0;

        for (int y = 0; y < height; y += step)
        {
            for (int x = 0; x < width; x += step)
            {
                Color c = image.GetPixel(x, y);
                double l = 0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B;
                sum += l;
                sumSq += l * l;
                count++;
                colors.Add(((int)(c.R * 31.0f) << 10) |
                    ((int)(c.G * 31.0f) << 5) | (int)(c.B * 31.0f));
            }
        }

        stats.Mean = count == 0 ? 0.0 : sum / count;
        double variance = count == 0 ? 0.0 : sumSq / count - stats.Mean * stats.Mean;
        stats.StdDev = Math.Sqrt(Math.Max(0.0, variance));
        stats.Colors = colors.Count;
        stats.CellMeans = new Color[6];

        for (int i = 0; i < 6; i++)
        {
            int x0 = (i % 3) * (width / 3);
            int y0 = (i / 3) * (height / 2);
            int x1 = (i % 3 + 1) * (width / 3);
            int y1 = (i / 3 + 1) * (height / 2);
            double r = 0.0, g = 0.0, b = 0.0;
            int n = 0;
            for (int y = y0 + 52; y < y1 - 12; y += 5)
            {
                for (int x = x0 + 12; x < x1 - 12; x += 5)
                {
                    Color c = image.GetPixel(x, y);
                    r += c.R;
                    g += c.G;
                    b += c.B;
                    n++;
                }
            }
            stats.CellMeans[i] = n == 0 ? Colors.Black :
                new Color((float)(r / n), (float)(g / n), (float)(b / n));
        }

        return stats;
    }

    private static void PrintStats(string tag, string path, Stats stats)
    {
        GD.Print($"[procedural-terrain] {tag} {path}");
        for (int i = 0; i < 6; i++)
        {
            Color c = stats.CellMeans[i];
            GD.Print($"[procedural-terrain]   {i} {MaterialNames[i],-12} " +
                $"rgb=({c.R:0.000},{c.G:0.000},{c.B:0.000})");
        }
    }

    private struct Stats
    {
        public double Mean;
        public double StdDev;
        public int Colors;
        public Color[] CellMeans;
    }
}
#endif
