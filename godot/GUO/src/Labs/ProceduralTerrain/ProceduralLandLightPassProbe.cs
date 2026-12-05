// SPDX-License-Identifier: BSD-2-Clause
#if GUO_LABS
using System;
using System.IO;
using Godot;
using GUO.Renderer;

namespace GUO.Labs.ProceduralTerrain;

/// <summary>
/// Proves the item-order fix for lamps on procedural land. The left rock quad
/// is drawn with the lab's borrowed mesh material; the right one is the same,
/// then an additive light sprite is drawn over it. The right quad must be
/// brighter. Saves build/procedural_land_lightpass.png.
/// </summary>
public partial class ProceduralLandLightPassProbe : Node
{
    private const string ScenePath =
        "res://src/Labs/ProceduralTerrain/ProceduralLandLightPassProbe.tscn";
    private const string ChildFlag = "--guo-land-lightpass-child";

    private const int Width = 760;
    private const int Height = 430;
    private const int Tile = 44;
    private const int Zoom = 4;
    private const int AtlasSize = 128;
    private const int AtlasX = 31;
    private const int AtlasY = 23;
    private const int LeftX = 56;
    private const int RightX = 430;
    private const int LandY = 120;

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
            GD.PrintErr("[procedural-land-lightpass] FAIL: " + ex);
            GetTree().Quit(1);
        }
    }

    private async System.Threading.Tasks.Task RenderAsync(string output)
    {
        GD.Print($"[procedural-land-lightpass] display={DisplayServer.GetName()} " +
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

        var host = new Node2D { Name = "ProceduralLandLightPassHost" };
        viewport.AddChild(host);

        Shader shader = GD.Load<Shader>(ProceduralTerrainLab.ShaderPath);
        if (shader == null)
        {
            throw new InvalidOperationException(
                "could not load " + ProceduralTerrainLab.ShaderPath);
        }

        Texture2D diamond = BuildAtlasDiamond();
        Texture2D light = BuildLight();
        MeshLayer layer = BuildRock(diamond);
        AddLabels(viewport);

        var batcher = new UltimaBatcher2D(host.GetCanvasItem());
        ProceduralTerrainLab.BatcherOverride = batcher;
        ProceduralTerrainLab.Command(null, new[] { "uoplandshader", "on" });
        if (!ReferenceEquals(ProceduralTerrainLab.Material, batcher.MeshMaterial) ||
            batcher.LandMaterial != null ||
            batcher.MeshMaterial.Shader != shader)
        {
            throw new InvalidOperationException(
                "lab did not adopt the batcher mesh material");
        }

        for (int i = 0; i < 10; i++)
        {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }

        batcher.BeginFrame();
        batcher.Begin();

        batcher.PushUiTransform(new Transform2D(
            new Vector2(Zoom, 0), new Vector2(0, Zoom),
            new Vector2(LeftX, LandY)));
        batcher.DrawMeshLayer(layer);
        batcher.ClipEnd();

        batcher.PushUiTransform(new Transform2D(
            new Vector2(Zoom, 0), new Vector2(0, Zoom),
            new Vector2(RightX, LandY)));
        batcher.DrawMeshLayer(layer);
        batcher.SetBlendState(BlendState.Additive);
        batcher.Draw(light, Vector2.Zero, new Vector3(0f, 0f, 1f), 0f);
        batcher.SetBlendState(BlendState.AlphaBlend);
        batcher.ClipEnd();

        batcher.End();

        await ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
        using Image image = Capture(viewport, Width, Height);
        LightPassStats stats = Measure(image);

        ProceduralTerrainLab.Command(null, new[] { "uoplandshader", "off" });
        ProceduralTerrainLab.BatcherOverride = null;
        batcher.Dispose();

        Save(output, image, stats);
        GetTree().Quit(stats.Pass ? 0 : 1);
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

    private static MeshLayer BuildRock(Texture2D diamond)
    {
        var layer = new MeshLayer();
        layer.EnsureCapacity(1);
        layer.Count = 1;
        layer.WriteQuadAt(0, diamond,
            new GUO.Compat.Rectangle(AtlasX, AtlasY, Tile, Tile),
            0, 0, ShaderHueTranslator.GetHueVector(0), 0f);
        layer.Vertices[0].MaterialId = 5;
        layer.Vertices[0].NeighborMaterials = new Vector4(255f, 255f, 255f, 255f);
        layer.Vertices[0].TileX = 3;
        layer.Vertices[0].TileY = 2;
        layer.Vertices[0].Normal0 = Vector3.Back;
        layer.Vertices[0].Normal1 = Vector3.Back;
        layer.Vertices[0].Normal2 = Vector3.Back;
        layer.Vertices[0].Normal3 = Vector3.Back;
        layer.ResetVisibility();
        layer.SetVisible(0, 0xFF);
        layer.BuildVisibleIndices();
        return layer;
    }

    private static Texture2D BuildLight()
    {
        int size = Tile;
        using var image = Image.CreateEmpty(size, size, false, Image.Format.Rgba8);
        float centre = size * 0.5f;
        float radius = size * 0.42f;

        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                float dx = x + 0.5f - centre;
                float dy = y + 0.5f - centre;
                float r = MathF.Sqrt(dx * dx + dy * dy) / radius;
                float falloff = Math.Clamp(1f - r, 0f, 1f);
                falloff *= falloff;
                image.SetPixel(x, y, new Color(1f, 1f, 1f, falloff));
            }
        }

        return ImageTexture.CreateFromImage(image);
    }

    private static void AddLabels(SubViewport viewport)
    {
        AddLabel(viewport,
            "PROCEDURAL LAND LIGHT PASS - additive light drawn after land",
            16, 14, 730, 26, 17, new Color(0.92f, 0.94f, 0.86f, 0.95f));
        AddLabel(viewport, "LAND ONLY", LeftX, 82, 220, 22, 14,
            new Color(0.86f, 0.90f, 0.82f, 0.90f));
        AddLabel(viewport, "LAND + ADDITIVE LIGHT", RightX, 82, 300, 22, 14,
            new Color(0.86f, 0.90f, 0.82f, 0.90f));
        AddLabel(viewport, "the lab reuses the batcher mesh material, so land keeps its item order",
            16, 360, 720, 18, 11, new Color(0.74f, 0.80f, 0.72f, 0.85f));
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

    private static LightPassStats Measure(Image image)
    {
        var stats = new LightPassStats
        {
            Left = MeanLuma(image, LeftX, LandY),
            Right = MeanLuma(image, RightX, LandY),
        };
        stats.Delta = stats.Right - stats.Left;
        stats.Pass = stats.Left > 0.02f && stats.Delta > 0.02f;
        return stats;
    }

    private static float MeanLuma(Image image, int x, int y)
    {
        double sum = 0;
        int n = 0;
        int size = Tile * Zoom;

        for (int py = 0; py < size; py += 4)
        {
            for (int px = 0; px < size; px += 4)
            {
                Color c = image.GetPixel(x + px, y + py);
                sum += c.R * 0.299 + c.G * 0.587 + c.B * 0.114;
                n++;
            }
        }

        return n == 0 ? 0f : (float)(sum / n);
    }

    private static void Save(string output, Image image, LightPassStats stats)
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

        GD.Print($"[procedural-land-lightpass] land_only={stats.Left:0.000} " +
            $"land_plus_light={stats.Right:0.000} delta={stats.Delta:+0.000;-0.000}");

        string line = $"[procedural-land-lightpass] " +
            $"{(stats.Pass ? "PASS" : "FAIL")} path={output} " +
            $"size={Width}x{Height} lit_delta={stats.Delta:0.000}";
        if (stats.Pass)
        {
            GD.Print(line);
        }
        else
        {
            GD.PrintErr(line);
        }
    }

    private void RelaunchWindowed(string output)
    {
        GD.Print("[procedural-land-lightpass] headless display cannot rasterize; " +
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
            GD.PrintErr($"[procedural-land-lightpass] FAIL: capture child exited " +
                $"{exitCode} without writing {output}");
            GetTree().Quit(1);
            return;
        }

        using Image image = Image.LoadFromFile(output);
        if (image == null)
        {
            GD.PrintErr("[procedural-land-lightpass] FAIL: could not load " + output);
            GetTree().Quit(1);
            return;
        }

        LightPassStats stats = Measure(image);
        try
        {
            Save(output, image, stats);
        }
        catch (Exception ex)
        {
            GD.PrintErr("[procedural-land-lightpass] FAIL: " + ex.Message);
            GetTree().Quit(1);
            return;
        }

        GetTree().Quit(stats.Pass ? 0 : 1);
    }

    private static string OutputPath()
    {
        string configured = System.Environment.GetEnvironmentVariable(
            "GUO_PROCEDURAL_LAND_LIGHTPASS_PROBE");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return Path.GetFullPath(configured);
        }

        string project = ProjectSettings.GlobalizePath("res://");
        return Path.GetFullPath(Path.Combine(project, "..", "..", "build",
            "procedural_land_lightpass.png"));
    }

    private struct LightPassStats
    {
        public float Left;
        public float Right;
        public float Delta;
        public bool Pass;
    }
}
#endif
