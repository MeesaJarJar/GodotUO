// SPDX-License-Identifier: BSD-2-Clause
#if GUO_LABS
using System;
using System.IO;
using Godot;
using GUO.Renderer;

namespace GUO.Labs.ProceduralTerrain;

/// <summary>
/// Visual proof of the in-game canvas land shader without a UO install: four
/// synthetic land quads (grass, dirt, sand, cobblestone) go through the real
/// MeshLayer writer and UltimaBatcher2D, under the real procedural_land
/// shader. It proves CUSTOM0.w reaches the shader, that the native 44x44
/// diamond alpha is preserved, and that the four material ids shade
/// differently. Saves build/procedural_land_mesh_probe.png.
///
/// Like the grid probe, a headless start re-executes the scene with a real
/// renderer for capture; the documented command still produces the PNG.
/// </summary>
public partial class ProceduralLandMeshProbe : Node
{
    private const string ScenePath =
        "res://src/Labs/ProceduralTerrain/ProceduralLandMeshProbe.tscn";
    private const string ChildFlag = "--guo-land-mesh-child";
    private const int Width = 720;
    private const int Height = 600;

    // Four 44x44 UO land tiles, 4x magnified: local 66 px stride with the
    // 44 px quad leaves a gap so the diamond corners are visible.
    private const int Zoom = 4;
    private const int Tile = 44;
    private const int Stride = 66;
    private const int HostX = 60;
    private const int HostY = 84;

    private static readonly byte[] MaterialIds = { 0, 1, 2, 3 };
    private static readonly string[] MaterialNames = { "GRASS", "DIRT", "SAND", "COBBLESTONE" };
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
            GD.PrintErr("[procedural-land-mesh] FAIL: " + ex);
            GetTree().Quit(1);
        }
    }

    private async System.Threading.Tasks.Task RenderAsync(string output)
    {
        GD.Print($"[procedural-land-mesh] display={DisplayServer.GetName()} " +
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

        var background = new ColorRect
        {
            Color = Background,
            Position = Vector2.Zero,
            Size = new Vector2(Width, Height),
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        viewport.AddChild(background);

        // VERTEX in the shader is this local position; the view transform
        // below magnifies the pixels, it does not change world_scale's meaning.
        // (Begin overwrites the target canvas item's transform, so the camera
        // transform has to be passed there rather than set on the Node2D.)
        var host = new Node2D { Name = "ProceduralLandHost" };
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
        material.SetShaderParameter("transitions_enabled", false);
        material.SetShaderParameter("transition_band", 0.18f);
        material.SetShaderParameter("transition_warp", 0.04f);
        material.SetShaderParameter("tile_space", true);
        material.SetShaderParameter("sprite_world_scale", 0.034f);
        material.SetShaderParameter("debug_materials", false);

        using var batcher = new UltimaBatcher2D(host.GetCanvasItem());
        batcher.AdoptLandMaterial(material);

        Texture2D diamond = BuildDiamond();
        var layer = new MeshLayer();
        layer.EnsureCapacity(MaterialIds.Length);
        layer.Count = MaterialIds.Length;

        Vector3 hue = ShaderHueTranslator.GetHueVector(0);
        for (int i = 0; i < MaterialIds.Length; i++)
        {
            int col = i % 2;
            int row = i / 2;
            layer.WriteQuadAt(i, diamond, new GUO.Compat.Rectangle(0, 0, Tile, Tile),
                col * Stride, row * Stride, hue, 0f);
            layer.Vertices[i].MaterialId = MaterialIds[i];
            layer.Vertices[i].NeighborMaterials = new Vector4(255f, 255f, 255f, 255f);
            layer.Vertices[i].TileX = (i % 2) * 2;
            layer.Vertices[i].TileY = (i / 2) * 2;
        }

        layer.ResetVisibility();
        for (int i = 0; i < MaterialIds.Length; i++)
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
        batcher.Begin(new Transform2D(
            new Vector2(Zoom, 0), new Vector2(0, Zoom), new Vector2(HostX, HostY)));
        batcher.DrawMeshLayer(layer);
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

        MeshStats stats = Measure(image);
        Save(output, image, stats);
        GetTree().Quit(0);
    }

    private static Texture2D BuildDiamond()
    {
        using var image = Image.CreateEmpty(Tile, Tile, false, Image.Format.Rgba8);
        float half = Tile * 0.5f;

        for (int y = 0; y < Tile; y++)
        {
            for (int x = 0; x < Tile; x++)
            {
                float d = Math.Abs(x + 0.5f - half) + Math.Abs(y + 0.5f - half);
                // The native land texture is opaque inside the diamond and
                // alpha 0 outside; the shader must keep exactly that alpha.
                image.SetPixel(x, y, d <= half ? Colors.White : new Color(1f, 1f, 1f, 0f));
            }
        }

        return ImageTexture.CreateFromImage(image);
    }

    private static void AddLabels(SubViewport viewport)
    {
        var title = new Label
        {
            Text = "PROCEDURAL LAND MESH  -  CUSTOM0.w material id, diamond alpha preserved",
            Position = new Vector2(16, 14),
            Size = new Vector2(Width - 32, 26),
            MouseFilter = Control.MouseFilterEnum.Ignore,
            LabelSettings = new LabelSettings
            {
                FontSize = 17,
                FontColor = new Color(0.92f, 0.94f, 0.86f, 0.95f),
                OutlineSize = 4,
                OutlineColor = new Color(0f, 0f, 0f, 0.60f),
            },
        };
        viewport.AddChild(title);

        for (int i = 0; i < MaterialIds.Length; i++)
        {
            int col = i % 2;
            int row = i / 2;
            float x = HostX + col * Stride * Zoom;
            float y = HostY + (row * Stride + Tile) * Zoom + 4f;

            var label = new Label
            {
                Text = $"{MaterialNames[i]}  id {MaterialIds[i]}",
                Position = new Vector2(x, y),
                Size = new Vector2(Tile * Zoom, 22),
                MouseFilter = Control.MouseFilterEnum.Ignore,
                LabelSettings = new LabelSettings
                {
                    FontSize = 13,
                    FontColor = new Color(0.86f, 0.90f, 0.82f, 0.90f),
                    OutlineSize = 3,
                    OutlineColor = new Color(0f, 0f, 0f, 0.55f),
                },
            };
            viewport.AddChild(label);
        }
    }

    private static void Save(string output, Image image, MeshStats stats)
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
            Color c = stats.Means[i];
            GD.Print($"[procedural-land-mesh]   {i} {MaterialNames[i],-12} " +
                $"rgb=({c.R:0.000},{c.G:0.000},{c.B:0.000})");
        }

        bool pass = stats.CornersClear && stats.CentersDrawn && stats.MinDistance >= 0.02f;
        string line = $"[procedural-land-mesh] {(pass ? "PASS" : "FAIL")} path={output} " +
            $"size={Width}x{Height} corners={(stats.CornersClear ? "clear" : "NOT")} " +
            $"centres={(stats.CentersDrawn ? "drawn" : "BLANK")} " +
            $"min_rgb_distance={stats.MinDistance:0.000}";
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
            throw new InvalidOperationException("mesh probe image did not prove the material");
        }
    }

    private static MeshStats Measure(Image image)
    {
        var stats = new MeshStats();
        stats.Means = new Color[MaterialIds.Length];
        stats.CornersClear = true;
        stats.CentersDrawn = true;
        stats.MinDistance = 1f;

        for (int i = 0; i < MaterialIds.Length; i++)
        {
            int col = i % 2;
            int row = i / 2;
            int tileX = HostX + col * Stride * Zoom;
            int tileY = HostY + row * Stride * Zoom;

            // The top-left corner of the quad is outside the diamond mask.
            Color corner = image.GetPixel(tileX + 8, tileY + 8);
            stats.CornersClear &= Math.Abs(corner.R - Background.R) < 0.02f
                && Math.Abs(corner.G - Background.G) < 0.02f
                && Math.Abs(corner.B - Background.B) < 0.02f;

            Color center = image.GetPixel(tileX + (Tile * Zoom) / 2,
                tileY + (Tile * Zoom) / 2);
            stats.CentersDrawn &= Math.Abs(center.R - Background.R)
                + Math.Abs(center.G - Background.G)
                + Math.Abs(center.B - Background.B) > 0.05f;

            double r = 0, g = 0, b = 0;
            int n = 0;
            for (int y = 0; y < Tile; y += 2)
            {
                for (int x = 0; x < Tile; x += 2)
                {
                    // A diamond-shaped sample, well inside the alpha edge.
                    if (Math.Abs(x + 0.5f - Tile * 0.5f)
                        + Math.Abs(y + 0.5f - Tile * 0.5f) > Tile * 0.30f)
                    {
                        continue;
                    }

                    Color c = image.GetPixel(tileX + x * Zoom + Zoom / 2,
                        tileY + y * Zoom + Zoom / 2);
                    r += c.R;
                    g += c.G;
                    b += c.B;
                    n++;
                }
            }

            stats.Means[i] = n == 0
                ? Colors.Black
                : new Color((float)(r / n), (float)(g / n), (float)(b / n));
        }

        for (int a = 0; a < MaterialIds.Length; a++)
        {
            for (int b = a + 1; b < MaterialIds.Length; b++)
            {
                Color x = stats.Means[a];
                Color y = stats.Means[b];
                float distance = Math.Abs(x.R - y.R) + Math.Abs(x.G - y.G)
                    + Math.Abs(x.B - y.B);
                stats.MinDistance = Math.Min(stats.MinDistance, distance);
            }
        }

        return stats;
    }

    private void RelaunchWindowed(string output)
    {
        GD.Print("[procedural-land-mesh] headless display cannot rasterize; " +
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
            GD.PrintErr($"[procedural-land-mesh] FAIL: capture child exited {exitCode} " +
                $"without writing {output}");
            GetTree().Quit(1);
            return;
        }

        using Image image = Image.LoadFromFile(output);
        if (image == null)
        {
            GD.PrintErr("[procedural-land-mesh] FAIL: could not load " + output);
            GetTree().Quit(1);
            return;
        }

        MeshStats stats = Measure(image);
        try
        {
            Save(output, image, stats);
        }
        catch (Exception ex)
        {
            GD.PrintErr("[procedural-land-mesh] FAIL: " + ex.Message);
            GetTree().Quit(1);
            return;
        }

        GetTree().Quit(0);
    }

    private static string OutputPath()
    {
        string configured = System.Environment.GetEnvironmentVariable(
            "GUO_PROCEDURAL_LAND_MESH_PROBE");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return Path.GetFullPath(configured);
        }

        string project = ProjectSettings.GlobalizePath("res://");
        return Path.GetFullPath(Path.Combine(project, "..", "..", "build",
            "procedural_land_mesh_probe.png"));
    }

    private struct MeshStats
    {
        public Color[] Means;
        public bool CornersClear;
        public bool CentersDrawn;
        public float MinDistance;
    }
}
#endif
