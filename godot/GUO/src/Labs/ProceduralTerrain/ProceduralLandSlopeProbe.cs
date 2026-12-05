// SPDX-License-Identifier: BSD-2-Clause
#if GUO_LABS
using System;
using System.IO;
using Godot;
using GUO.Renderer;

namespace GUO.Labs.ProceduralTerrain;

/// <summary>
/// Slope proof for the procedural land material. Four materials are drawn
/// twice through the real MeshLayer/canvas path: once with a flat terrain
/// normal and once with a strongly tilted normal. The tilted row must shade
/// differently while the height debug row stays identical, which shows the
/// tile-space pattern is independent of the terrain normal. Saves
/// build/procedural_land_slope.png.
/// </summary>
public partial class ProceduralLandSlopeProbe : Node
{
    private const string ScenePath =
        "res://src/Labs/ProceduralTerrain/ProceduralLandSlopeProbe.tscn";
    private const string ChildFlag = "--guo-land-slope-child";

    private const int Width = 1140;
    private const int Height = 760;
    private const int Tile = 44;
    private const int Zoom = 4;
    private const int AtlasSize = 128;
    private const int AtlasX = 31;
    private const int AtlasY = 23;

    private const int CellW = 280;
    private const int CellH = 230;
    private const int RowY = 60;
    private const int HeightRowY = 520;

    private static readonly byte[] MaterialIds = { 0, 1, 2, 3 };
    private static readonly string[] MaterialNames =
        { "GRASS", "DIRT", "SAND", "COBBLESTONE" };
    private static readonly string[] DisplayNames =
        { "GRASS", "DIRT", "SAND", "COBBLE" };

    private static readonly Vector3 FlatNormal = Vector3.Back;
    private static readonly Vector3 SlopeNormal =
        new Vector3(-0.78f, -0.585f, 0.20f).Normalized();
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
            GD.PrintErr("[procedural-land-slope] FAIL: " + ex);
            GetTree().Quit(1);
        }
    }

    private async System.Threading.Tasks.Task RenderAsync(string output)
    {
        GD.Print($"[procedural-land-slope] display={DisplayServer.GetName()} " +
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

        viewport.AddChild(new ColorRect
        {
            Color = Background,
            Position = Vector2.Zero,
            Size = new Vector2(Width, Height),
            MouseFilter = Control.MouseFilterEnum.Ignore,
        });

        var host = new Node2D { Name = "ProceduralLandSlopeHost" };
        viewport.AddChild(host);

        Shader shader = GD.Load<Shader>(ProceduralTerrainLab.ShaderPath);
        if (shader == null)
        {
            throw new InvalidOperationException(
                "could not load " + ProceduralTerrainLab.ShaderPath);
        }

        Texture2D diamond = BuildAtlasDiamond();
        using var batcher = new UltimaBatcher2D(host.GetCanvasItem());

        var flat = new MeshLayer[MaterialIds.Length];
        var slope = new MeshLayer[MaterialIds.Length];
        var flatMaterial = MakeMaterial(shader);
        var slopeMaterial = MakeMaterial(shader);
        var heightFlatMaterial = MakeMaterial(shader, debugView: 2);
        var heightSlopeMaterial = MakeMaterial(shader, debugView: 2);

        for (int i = 0; i < MaterialIds.Length; i++)
        {
            flat[i] = BuildSingle(diamond, MaterialIds[i], i + 1, 3, FlatNormal);
            slope[i] = BuildSingle(diamond, MaterialIds[i], i + 1, 3, SlopeNormal);
        }

        MeshLayer heightFlat = BuildSingle(diamond, 0, 7, 9, FlatNormal);
        MeshLayer heightSlope = BuildSingle(diamond, 0, 7, 9, SlopeNormal);

        AddLabels(viewport);

        for (int i = 0; i < 10; i++)
        {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }

        batcher.BeginFrame();
        batcher.Begin();

        for (int i = 0; i < MaterialIds.Length; i++)
        {
            int x = 10 + i * CellW;
            DrawCell(batcher, flat[i], flatMaterial, x, RowY);
            DrawCell(batcher, slope[i], slopeMaterial, x, RowY + CellH);
        }

        batcher.AdoptLandMaterial(heightFlatMaterial);
        batcher.PushUiTransform(new Transform2D(
            new Vector2(Zoom, 0), new Vector2(0, Zoom),
            new Vector2(10, HeightRowY + 30)));
        batcher.DrawMeshLayer(heightFlat);
        batcher.ClipEnd();

        batcher.AdoptLandMaterial(heightSlopeMaterial);
        batcher.PushUiTransform(new Transform2D(
            new Vector2(Zoom, 0), new Vector2(0, Zoom),
            new Vector2(290, HeightRowY + 30)));
        batcher.DrawMeshLayer(heightSlope);
        batcher.ClipEnd();

        batcher.End();

        await ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
        using Image image = Capture(viewport, Width, Height);
        SlopeStats stats = Measure(image);

        Save(output, image, stats);
        GetTree().Quit(stats.Pass ? 0 : 1);
    }

    private static void DrawCell(UltimaBatcher2D batcher, MeshLayer layer,
        ShaderMaterial material, int x, int y)
    {
        batcher.AdoptLandMaterial(material);

        batcher.PushUiTransform(new Transform2D(0f, new Vector2(x, y + 34)));
        batcher.DrawMeshLayer(layer);
        batcher.ClipEnd();

        batcher.PushUiTransform(new Transform2D(
            new Vector2(Zoom, 0), new Vector2(0, Zoom),
            new Vector2(x + 82, y + 12)));
        batcher.DrawMeshLayer(layer);
        batcher.ClipEnd();
    }

    private static ShaderMaterial MakeMaterial(Shader shader, int debugView = 0)
    {
        var material = new ShaderMaterial { Shader = shader };
        material.SetShaderParameter("world_scale", ProceduralTerrainLab.DefaultWorldScale);
        material.SetShaderParameter("sprite_world_scale", ProceduralTerrainLab.SpriteWorldScale);
        material.SetShaderParameter("tile_space", true);
        material.SetShaderParameter("world_offset", Vector2.Zero);
        material.SetShaderParameter("light_direction",
            new Vector3(-0.55f, -0.62f, 0.60f).Normalized());
        material.SetShaderParameter("light_color", new Color(1.00f, 0.95f, 0.86f));
        material.SetShaderParameter("light_energy", 1.25f);
        material.SetShaderParameter("sky_color", new Color(0.46f, 0.57f, 0.72f));
        material.SetShaderParameter("ground_color", new Color(0.19f, 0.16f, 0.12f));
        material.SetShaderParameter("normal_strength", 0.72f);
        material.SetShaderParameter("exposure", 1.2f);
        material.SetShaderParameter("moisture_bias", 0.0f);
        material.SetShaderParameter("detail", 1.0f);
        material.SetShaderParameter("roughness_scale", 1.0f);
        material.SetShaderParameter("specular_scale", 1.0f);
        material.SetShaderParameter("height_strength", 1.0f);
        material.SetShaderParameter("game_light_mix", 0.0f);
        material.SetShaderParameter("forced_material", -1);
        material.SetShaderParameter("forced_stretched", false);
        material.SetShaderParameter("debug_materials", false);
        material.SetShaderParameter("debug_view", debugView);
        material.SetShaderParameter("transitions_enabled", false);
        material.SetShaderParameter("transition_band", 0.18f);
        material.SetShaderParameter("transition_warp", 0.04f);
        return material;
    }

    private static Texture2D BuildAtlasDiamond()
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

    private static MeshLayer BuildSingle(Texture2D diamond, byte id, int tileX,
        int tileY, Vector3 normal)
    {
        var layer = new MeshLayer();
        layer.EnsureCapacity(1);
        layer.Count = 1;
        layer.WriteQuadAt(0, diamond,
            new GUO.Compat.Rectangle(AtlasX, AtlasY, Tile, Tile),
            0, 0, ShaderHueTranslator.GetHueVector(0), 0f);
        layer.Vertices[0].MaterialId = id;
        layer.Vertices[0].NeighborMaterials = new Vector4(255f, 255f, 255f, 255f);
        layer.Vertices[0].TileX = tileX;
        layer.Vertices[0].TileY = tileY;
        layer.Vertices[0].Normal0 = normal;
        layer.Vertices[0].Normal1 = normal;
        layer.Vertices[0].Normal2 = normal;
        layer.Vertices[0].Normal3 = normal;
        layer.ResetVisibility();
        layer.SetVisible(0, 0xFF);
        layer.BuildVisibleIndices();
        return layer;
    }

    private static void AddLabels(SubViewport viewport)
    {
        AddLabel(viewport,
            "PROCEDURAL LAND SLOPE - flat (top) vs tilted normal (bottom), height debug below",
            16, 14, 1100, 26, 17, new Color(0.92f, 0.94f, 0.86f, 0.95f));

        for (int i = 0; i < MaterialNames.Length; i++)
        {
            int x = 10 + i * CellW;
            AddLabel(viewport, DisplayNames[i] + " flat", x, RowY + 2, 190, 18, 12,
                new Color(0.86f, 0.90f, 0.82f, 0.90f));
            AddLabel(viewport, DisplayNames[i] + " slope", x, RowY + CellH + 2,
                190, 18, 12, new Color(0.86f, 0.90f, 0.82f, 0.90f));
            AddLabel(viewport, "1:1", x, RowY + 22, 40, 16, 10,
                new Color(0.72f, 0.78f, 0.70f, 0.80f));
            AddLabel(viewport, "4x", x + 82, RowY + 2, 40, 16, 10,
                new Color(0.72f, 0.78f, 0.70f, 0.80f));
        }

        AddLabel(viewport, "GRASS height flat", 10, HeightRowY + 2, 220, 18, 12,
            new Color(0.86f, 0.90f, 0.82f, 0.90f));
        AddLabel(viewport, "GRASS height slope", 290, HeightRowY + 2, 220, 18, 12,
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

    private static Image Capture(SubViewport viewport, int width, int height)
    {
        Texture2D texture = viewport.GetTexture();
        if (texture == null)
        {
            throw new InvalidOperationException("SubViewport has no texture");
        }

        Image image = texture.GetImage();
        if (image == null || image.GetWidth() != width || image.GetHeight() != height)
        {
            image?.Dispose();
            throw new InvalidOperationException("SubViewport returned an invalid image");
        }

        return image;
    }

    private static void Save(string output, Image image, SlopeStats stats)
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

        for (int i = 0; i < MaterialIds.Length; i++)
        {
            GD.Print($"[procedural-land-slope] {MaterialNames[i],-12} " +
                $"flat={stats.FlatLuma[i]:0.000} slope={stats.SlopeLuma[i]:0.000} " +
                $"delta={stats.SlopeLuma[i] - stats.FlatLuma[i]:+0.000;-0.000}");
        }

        GD.Print($"[procedural-land-slope] height flat={Fmt(stats.HeightFlat)} " +
            $"slope={Fmt(stats.HeightSlope)} delta={stats.HeightDelta:0.0000}");

        string line = $"[procedural-land-slope] {(stats.Pass ? "PASS" : "FAIL")} " +
            $"path={output} size={Width}x{Height} drawn={stats.Drawn} " +
            $"shade_delta={stats.MinShadeDelta:0.000} " +
            $"height_invariant={stats.HeightInvariant}";
        if (stats.Pass)
        {
            GD.Print(line);
        }
        else
        {
            GD.PrintErr(line);
        }
    }

    private static SlopeStats Measure(Image image)
    {
        var stats = new SlopeStats
        {
            FlatLuma = new float[MaterialIds.Length],
            SlopeLuma = new float[MaterialIds.Length],
            Drawn = true,
            HeightInvariant = true,
            MinShadeDelta = 1f,
        };

        for (int i = 0; i < MaterialIds.Length; i++)
        {
            stats.FlatLuma[i] = MeanLuma(image, 10 + i * CellW, RowY);
            stats.SlopeLuma[i] = MeanLuma(image, 10 + i * CellW, RowY + CellH);

            if (stats.FlatLuma[i] <= 0.01f || stats.SlopeLuma[i] <= 0.01f)
            {
                stats.Drawn = false;
            }

            float delta = Math.Abs(stats.SlopeLuma[i] - stats.FlatLuma[i]);
            stats.MinShadeDelta = Math.Min(stats.MinShadeDelta, delta);
        }

        stats.HeightFlat = SampleHeight(image, 10, HeightRowY);
        stats.HeightSlope = SampleHeight(image, 290, HeightRowY);
        stats.HeightDelta = Math.Abs(stats.HeightFlat.R - stats.HeightSlope.R) +
            Math.Abs(stats.HeightFlat.G - stats.HeightSlope.G) +
            Math.Abs(stats.HeightFlat.B - stats.HeightSlope.B);
        stats.HeightInvariant = stats.HeightDelta < 0.01f;

        stats.Pass = stats.Drawn && stats.MinShadeDelta > 0.004f &&
            stats.HeightInvariant;
        return stats;
    }

    private static float MeanLuma(Image image, int cellX, int cellY)
    {
        int tileX = cellX + 82;
        int tileY = cellY + 12;
        double sum = 0;
        int n = 0;

        for (int y = 0; y < Tile; y += 2)
        {
            for (int x = 0; x < Tile; x += 2)
            {
                if (Math.Abs(x + 0.5f - Tile * 0.5f)
                    + Math.Abs(y + 0.5f - Tile * 0.5f) > Tile * 0.30f)
                {
                    continue;
                }

                Color c = image.GetPixel(tileX + x * Zoom + Zoom / 2,
                    tileY + y * Zoom + Zoom / 2);
                sum += Luma(c);
                n++;
            }
        }

        return n == 0 ? 0f : (float)(sum / n);
    }

    private static Color SampleHeight(Image image, int cellX, int cellY)
    {
        return image.GetPixel(cellX + 82 + (Tile * Zoom) / 2,
            cellY + 30 + (Tile * Zoom) / 2);
    }

    private void RelaunchWindowed(string output)
    {
        GD.Print("[procedural-land-slope] headless display cannot rasterize; " +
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
            GD.PrintErr($"[procedural-land-slope] FAIL: capture child exited " +
                $"{exitCode} without writing {output}");
            GetTree().Quit(1);
            return;
        }

        using Image image = Image.LoadFromFile(output);
        if (image == null)
        {
            GD.PrintErr("[procedural-land-slope] FAIL: could not load " + output);
            GetTree().Quit(1);
            return;
        }

        SlopeStats stats = Measure(image);
        try
        {
            Save(output, image, stats);
        }
        catch (Exception ex)
        {
            GD.PrintErr("[procedural-land-slope] FAIL: " + ex.Message);
            GetTree().Quit(1);
            return;
        }

        GetTree().Quit(stats.Pass ? 0 : 1);
    }

    private static string OutputPath()
    {
        string configured = System.Environment.GetEnvironmentVariable(
            "GUO_PROCEDURAL_LAND_SLOPE_PROBE");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return Path.GetFullPath(configured);
        }

        string project = ProjectSettings.GlobalizePath("res://");
        return Path.GetFullPath(Path.Combine(project, "..", "..", "build",
            "procedural_land_slope.png"));
    }

    private static float Luma(Color c) =>
        c.R * 0.299f + c.G * 0.587f + c.B * 0.114f;

    private static string Fmt(Color c) =>
        $"({c.R:0.000},{c.G:0.000},{c.B:0.000})";

    private struct SlopeStats
    {
        public float[] FlatLuma;
        public float[] SlopeLuma;
        public Color HeightFlat;
        public Color HeightSlope;
        public bool Drawn;
        public bool HeightInvariant;
        public float MinShadeDelta;
        public float HeightDelta;
        public bool Pass;
    }
}
#endif
