// SPDX-License-Identifier: BSD-2-Clause
#if GUO_LABS
using System;
using System.IO;
using Godot;
using GUO.Renderer;

namespace GUO.Labs.ProceduralTerrain;

/// <summary>
/// Soft-transition proof: three adjacent flat diamonds (grass, dirt,
/// cobblestone) carry real CUSTOM1 neighbour ids through MeshLayer and the
/// land shader. Renders 1:1 and 4x, saves build/procedural_land_transitions.png
/// and samples across both shared edges.
/// </summary>
public partial class ProceduralLandTransitionProbe : Node
{
    private const string ScenePath =
        "res://src/Labs/ProceduralTerrain/ProceduralLandTransitionProbe.tscn";
    private const string ChildFlag = "--guo-land-transition-child";
    private const int Width = 520;
    private const int Height = 620;
    private const int Tile = 44;
    private const int Zoom = 4;
    private const int GroupX = 40;
    private const int GroupY = 80;
    private const int ZoomYOffset = 120;
    // Land art arrives on an atlas page; use a subrect so the probe proves the
    // shader's local UV comes from CUSTOM1.zw, not the atlas UV.
    private const int AtlasSize = 128;
    private const int AtlasX = 31;
    private const int AtlasY = 23;

    private static readonly byte[] MaterialIds = { 0, 1, 3 };
    private static readonly string[] MaterialNames = { "GRASS", "DIRT", "COBBLESTONE" };
    private static readonly Color Background = new(0.035f, 0.040f, 0.050f);

    public override async void _Ready()
    {
        string output = OutputPath();
        bool child = Array.IndexOf(OS.GetCmdlineUserArgs(), ChildFlag) >= 0;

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
            GD.PrintErr("[procedural-land-transition] FAIL: " + ex);
            GetTree().Quit(1);
        }
    }

    private async System.Threading.Tasks.Task RenderAsync(string output)
    {
        GD.Print($"[procedural-land-transition] display={DisplayServer.GetName()} " +
            $"renderer={RenderingServer.GetVideoAdapterName()}");

        var viewport = new SubViewport
        {
            Size = new Vector2I(Width, Height),
            RenderTargetUpdateMode = SubViewport.UpdateMode.Always,
            TransparentBg = false,
            RenderTargetClearMode = SubViewport.ClearMode.Always,
            Msaa2D = Viewport.Msaa.Disabled,
        };
        AddChild(viewport);

        var background = new ColorRect
        {
            Color = Background,
            Position = Vector2.Zero,
            Size = new Vector2(Width, Height),
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        viewport.AddChild(background);

        var host = new Node2D { Name = "ProceduralLandTransitionHost" };
        viewport.AddChild(host);

        Shader shader = GD.Load<Shader>(ProceduralTerrainLab.ShaderPath);
        if (shader == null)
        {
            throw new InvalidOperationException(
                "could not load " + ProceduralTerrainLab.ShaderPath);
        }

        var material = new ShaderMaterial { Shader = shader };
        material.SetShaderParameter("world_scale", ProceduralTerrainLab.DefaultWorldScale);
        material.SetShaderParameter("world_offset", Vector2.Zero);
        material.SetShaderParameter("light_direction",
            new Vector3(-0.55f, -0.62f, 0.60f).Normalized());
        material.SetShaderParameter("light_color", new Color(1.00f, 0.95f, 0.86f));
        material.SetShaderParameter("light_energy", 1.25f);
        material.SetShaderParameter("sky_color", new Color(0.46f, 0.57f, 0.72f));
        material.SetShaderParameter("ground_color", new Color(0.19f, 0.16f, 0.12f));
        material.SetShaderParameter("normal_strength", 0.72f);
        material.SetShaderParameter("exposure", 1.15f);
        material.SetShaderParameter("moisture_bias", 0.0f);
        material.SetShaderParameter("detail", 1.0f);
        material.SetShaderParameter("forced_material", -1);
        material.SetShaderParameter("forced_stretched", false);
        material.SetShaderParameter("debug_materials", false);
        material.SetShaderParameter("transitions_enabled", true);
        material.SetShaderParameter("transition_band", 0.18f);
        material.SetShaderParameter("transition_warp", 0.04f);
        material.SetShaderParameter("tile_space", true);
        material.SetShaderParameter("sprite_world_scale", 0.034f);

        using var batcher = new UltimaBatcher2D(host.GetCanvasItem());
        batcher.AdoptLandMaterial(material);

        Texture2D diamond = BuildDiamond();
        var layer = new MeshLayer();
        layer.EnsureCapacity(3);
        layer.Count = 3;

        // Tile origins (0,0), (22,22), (44,44): their 44x44 diamonds share
        // edges, exactly as chunk land does.
        Vector3 hue = ShaderHueTranslator.GetHueVector(0);
        for (int i = 0; i < 3; i++)
        {
            layer.WriteQuadAt(i, diamond,
                new GUO.Compat.Rectangle(AtlasX, AtlasY, Tile, Tile),
                i * 22, i * 22, hue, 0f);
            layer.Vertices[i].MaterialId = MaterialIds[i];
            layer.Vertices[i].TileX = i;
            layer.Vertices[i].TileY = 0;
        }

        // x+1, x-1, y+1, y-1. Only the row's horizontal neighbours are real.
        layer.Vertices[0].NeighborMaterials = new Vector4(1f, 255f, 255f, 255f);
        layer.Vertices[1].NeighborMaterials = new Vector4(3f, 0f, 255f, 255f);
        layer.Vertices[2].NeighborMaterials = new Vector4(255f, 1f, 255f, 255f);

        layer.ResetVisibility();
        for (int i = 0; i < 3; i++)
        {
            layer.SetVisible(i, 0xFF);
        }

        layer.BuildVisibleIndices();
        AddLabels(viewport);

        for (int i = 0; i < 10; i++)
        {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }

        batcher.BeginFrame();
        batcher.Begin(new Transform2D(0f, new Vector2(GroupX, GroupY)));
        batcher.DrawMeshLayer(layer);
        batcher.PushUiTransform(new Transform2D(
            new Vector2(Zoom, 0), new Vector2(0, Zoom),
            new Vector2(0, ZoomYOffset)));
        batcher.DrawMeshLayer(layer);
        batcher.ClipEnd();
        batcher.End();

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
        Save(output, image, stats);
        GetTree().Quit(0);
    }

    private static Texture2D BuildDiamond()
    {
        using var image = Image.CreateEmpty(AtlasSize, AtlasSize, false, Image.Format.Rgba8);
        float half = Tile * 0.5f;

        for (int y = 0; y < Tile; y++)
        {
            for (int x = 0; x < Tile; x++)
            {
                float d = Math.Abs(x + 0.5f - half) + Math.Abs(y + 0.5f - half);
                image.SetPixel(AtlasX + x, AtlasY + y,
                    d <= half ? Colors.White : new Color(1f, 1f, 1f, 0f));
            }
        }

        return ImageTexture.CreateFromImage(image);
    }

    private static void AddLabels(SubViewport viewport)
    {
        AddLabel(viewport, "PROCEDURAL LAND  -  CUSTOM1 soft material transitions",
            16, 12, 490, 26, 17, new Color(0.92f, 0.94f, 0.86f, 0.95f));
        AddLabel(viewport, "1:1", GroupX, 48, 100, 20, 14,
            new Color(0.82f, 0.88f, 0.78f));
        AddLabel(viewport, "4x zoom", GroupX, GroupY + ZoomYOffset - 24, 140, 20, 14,
            new Color(0.82f, 0.88f, 0.78f));
        AddLabel(viewport, "grass / dirt / cobblestone", GroupX,
            GroupY + ZoomYOffset + Tile * Zoom + 8, 360, 22, 13,
            new Color(0.86f, 0.90f, 0.82f, 0.90f));
    }

    private static void AddLabel(SubViewport viewport, string text, float x, float y,
        float width, float height, int size, Color color)
    {
        viewport.AddChild(new Label
        {
            Text = text,
            Position = new Vector2(x, y),
            Size = new Vector2(width, height),
            MouseFilter = Control.MouseFilterEnum.Ignore,
            LabelSettings = new LabelSettings
            {
                FontSize = size,
                FontColor = color,
                OutlineSize = 3,
                OutlineColor = new Color(0f, 0f, 0f, 0.55f),
            },
        });
    }

    private static void Save(string output, Image image, Stats stats)
    {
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

        GD.Print($"[procedural-land-transition] 1:1 grass={Fmt(stats.Grass1)} " +
            $"dirt={Fmt(stats.Dirt1)} edge={Fmt(stats.EdgeGrassDirt1)} " +
            $"blend={stats.BlendGrassDirt1}/{stats.Samples1} max_step={stats.MaxStep1:0.000}");
        GD.Print($"[procedural-land-transition] 1:1 dirt={Fmt(stats.Dirt1)} " +
            $"cobble={Fmt(stats.Cobble1)} edge={Fmt(stats.EdgeDirtCobble1)} " +
            $"blend={stats.BlendDirtCobble1}/{stats.Samples1}");
        GD.Print($"[procedural-land-transition] 4x grass={Fmt(stats.Grass4)} " +
            $"dirt={Fmt(stats.Dirt4)} edge={Fmt(stats.EdgeGrassDirt4)} " +
            $"blend={stats.BlendGrassDirt4}/{stats.Samples4} max_step={stats.MaxStep4:0.000}");
        GD.Print($"[procedural-land-transition] 4x dirt={Fmt(stats.Dirt4)} " +
            $"cobble={Fmt(stats.Cobble4)} edge={Fmt(stats.EdgeDirtCobble4)} " +
            $"blend={stats.BlendDirtCobble4}/{stats.Samples4}");

        bool pass = stats.BlendGrassDirt1 >= 3 && stats.BlendDirtCobble1 >= 3 &&
            stats.BlendGrassDirt4 >= 3 && stats.BlendDirtCobble4 >= 3 &&
            stats.MaxStep1 < 0.16f && stats.MaxStep4 < 0.16f;
        string line = $"[procedural-land-transition] {(pass ? "PASS" : "FAIL")} " +
            $"path={output} size={Width}x{Height} " +
            $"blend1={stats.BlendGrassDirt1}+{stats.BlendDirtCobble1} " +
            $"blend4={stats.BlendGrassDirt4}+{stats.BlendDirtCobble4} " +
            $"max_step1={stats.MaxStep1:0.000} max_step4={stats.MaxStep4:0.000}";

        if (pass)
        {
            GD.Print(line);
        }
        else
        {
            GD.PrintErr(line);
        }

        if (!pass)
        {
            throw new InvalidOperationException("transition probe found a hard edge");
        }
    }

    private static Stats Measure(Image image)
    {
        var stats = new Stats();

        int gx1 = GroupX + 22;
        int gy1 = GroupY + 22;
        int dx1 = GroupX + 44;
        int dy1 = GroupY + 44;
        int cx1 = GroupX + 66;
        int cy1 = GroupY + 66;
        int edgeGd1 = GroupX + 33;
        int edgeGd1Y = GroupY + 33;
        int edgeDc1 = GroupX + 55;
        int edgeDc1Y = GroupY + 55;

        stats.Grass1 = image.GetPixel(gx1, gy1);
        stats.Dirt1 = image.GetPixel(dx1, dy1);
        stats.Cobble1 = image.GetPixel(cx1, cy1);
        stats.EdgeGrassDirt1 = image.GetPixel(edgeGd1, edgeGd1Y);
        stats.EdgeDirtCobble1 = image.GetPixel(edgeDc1, edgeDc1Y);
        stats.BlendGrassDirt1 = BlendCount(image, edgeGd1, edgeGd1Y, 1, 8,
            stats.Grass1, stats.Dirt1, out stats.MaxStep1);
        stats.BlendDirtCobble1 = BlendCount(image, edgeDc1, edgeDc1Y, 1, 8,
            stats.Dirt1, stats.Cobble1, out _);
        stats.Samples1 = 17;

        int gx4 = GroupX + 22 * Zoom;
        int gy4 = GroupY + ZoomYOffset + 22 * Zoom;
        int dx4 = GroupX + 44 * Zoom;
        int dy4 = GroupY + ZoomYOffset + 44 * Zoom;
        int cx4 = GroupX + 66 * Zoom;
        int cy4 = GroupY + ZoomYOffset + 66 * Zoom;
        int edgeGd4 = GroupX + 33 * Zoom;
        int edgeGd4Y = GroupY + ZoomYOffset + 33 * Zoom;
        int edgeDc4 = GroupX + 55 * Zoom;
        int edgeDc4Y = GroupY + ZoomYOffset + 55 * Zoom;

        stats.Grass4 = image.GetPixel(gx4, gy4);
        stats.Dirt4 = image.GetPixel(dx4, dy4);
        stats.Cobble4 = image.GetPixel(cx4, cy4);
        stats.EdgeGrassDirt4 = image.GetPixel(edgeGd4, edgeGd4Y);
        stats.EdgeDirtCobble4 = image.GetPixel(edgeDc4, edgeDc4Y);
        stats.BlendGrassDirt4 = BlendCount(image, edgeGd4, edgeGd4Y, 2, 24,
            stats.Grass4, stats.Dirt4, out stats.MaxStep4);
        stats.BlendDirtCobble4 = BlendCount(image, edgeDc4, edgeDc4Y, 2, 24,
            stats.Dirt4, stats.Cobble4, out _);
        stats.Samples4 = 25;

        return stats;
    }

    private static int BlendCount(Image image, int x, int y, int step, int radius,
        Color a, Color b, out float maxStep)
    {
        int count = 0;
        float last = -1f;
        maxStep = 0f;

        for (int t = -radius; t <= radius; t += step)
        {
            Color c = image.GetPixel(x + t, y + t);
            if (IsBetween(c, a, b) && ColorDistance(c, a) > 0.02f &&
                ColorDistance(c, b) > 0.02f)
            {
                count++;
            }

            float luminance = c.R * 0.299f + c.G * 0.587f + c.B * 0.114f;
            if (last >= 0f)
            {
                maxStep = Mathf.Max(maxStep, Mathf.Abs(luminance - last));
            }

            last = luminance;
        }

        return count;
    }

    private static bool IsBetween(Color c, Color a, Color b)
    {
        const float tolerance = 0.07f;
        return c.R >= Mathf.Min(a.R, b.R) - tolerance &&
            c.R <= Mathf.Max(a.R, b.R) + tolerance &&
            c.G >= Mathf.Min(a.G, b.G) - tolerance &&
            c.G <= Mathf.Max(a.G, b.G) + tolerance &&
            c.B >= Mathf.Min(a.B, b.B) - tolerance &&
            c.B <= Mathf.Max(a.B, b.B) + tolerance;
    }

    private static float ColorDistance(Color a, Color b) =>
        Mathf.Abs(a.R - b.R) + Mathf.Abs(a.G - b.G) + Mathf.Abs(a.B - b.B);

    private static string Fmt(Color c) =>
        $"({c.R:0.00},{c.G:0.00},{c.B:0.00})";

    private void RelaunchWindowed(string output)
    {
        GD.Print("[procedural-land-transition] headless display cannot rasterize; " +
            "relaunching the same scene with the mobile renderer for capture");

        string project = ProjectSettings.GlobalizePath("res://");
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
        int exitCode = OS.Execute(OS.GetExecutablePath(), args, childOutput, true);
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
            GD.PrintErr($"[procedural-land-transition] FAIL: capture child exited " +
                $"{exitCode} without writing {output}");
            GetTree().Quit(1);
            return;
        }

        using Image image = Image.LoadFromFile(output);
        if (image == null)
        {
            GD.PrintErr("[procedural-land-transition] FAIL: could not load " + output);
            GetTree().Quit(1);
            return;
        }

        Stats stats = Measure(image);
        try
        {
            Save(output, image, stats);
        }
        catch (Exception ex)
        {
            GD.PrintErr("[procedural-land-transition] FAIL: " + ex.Message);
            GetTree().Quit(1);
            return;
        }

        GetTree().Quit(0);
    }

    private static string OutputPath()
    {
        string configured = System.Environment.GetEnvironmentVariable(
            "GUO_PROCEDURAL_LAND_TRANSITION_PROBE");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return Path.GetFullPath(configured);
        }

        string project = ProjectSettings.GlobalizePath("res://");
        return Path.GetFullPath(Path.Combine(project, "..", "..", "build",
            "procedural_land_transitions.png"));
    }

    private struct Stats
    {
        public Color Grass1, Dirt1, Cobble1, EdgeGrassDirt1, EdgeDirtCobble1;
        public Color Grass4, Dirt4, Cobble4, EdgeGrassDirt4, EdgeDirtCobble4;
        public int BlendGrassDirt1, BlendDirtCobble1, BlendGrassDirt4, BlendDirtCobble4;
        public int Samples1, Samples4;
        public float MaxStep1, MaxStep4;
    }
}
#endif
