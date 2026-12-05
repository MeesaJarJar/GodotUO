// SPDX-License-Identifier: BSD-2-Clause
#if GUO_LABS
using System;
using System.IO;
using Godot;
using GUO.Renderer;

namespace GUO.Labs.ProceduralTerrain;

/// <summary>
/// Lighting-response proof for the procedural land PBR. The same rock quad is
/// drawn at sun/moon brightness 0/1/2 and classic light 0.5/1.0/1.5. Mean
/// luminance must rise with both sliders, so the response is brightness, not
/// only colour. Saves build/procedural_land_lighting.png.
/// </summary>
public partial class ProceduralLandLightingProbe : Node
{
    private const string ScenePath =
        "res://src/Labs/ProceduralTerrain/ProceduralLandLightingProbe.tscn";
    private const string ChildFlag = "--guo-land-lighting-child";

    private const int Width = 790;
    private const int Height = 1020;
    private const int CellW = 250;
    private const int CellH = 230;
    private const int OriginX = 20;
    private const int OriginY = 70;
    private const int SunDirectionY = OriginY + 3 * CellH;
    private const int Tile = 44;
    private const int Zoom = 4;
    private const int AtlasSize = 128;
    private const int AtlasX = 31;
    private const int AtlasY = 23;

    private static readonly Vector3 TiltNormal =
        new Vector3(-0.78f, -0.585f, 0.20f).Normalized();
    private static readonly float[] SunMoon = { 0.0f, 1.0f, 2.0f };
    private static readonly float[] Classic = { 0.5f, 1.0f, 1.5f };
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
            GD.PrintErr("[procedural-land-lighting] FAIL: " + ex);
            GetTree().Quit(1);
        }
    }

    private async System.Threading.Tasks.Task RenderAsync(string output)
    {
        GD.Print($"[procedural-land-lighting] display={DisplayServer.GetName()} " +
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

        var host = new Node2D { Name = "ProceduralLandLightingHost" };
        viewport.AddChild(host);

        Shader shader = GD.Load<Shader>(ProceduralTerrainLab.ShaderPath);
        if (shader == null)
        {
            throw new InvalidOperationException(
                "could not load " + ProceduralTerrainLab.ShaderPath);
        }

        Texture2D diamond = BuildAtlasDiamond();
        MeshLayer layer = BuildRock(diamond, Vector3.Back);
        MeshLayer tiltedLayer = BuildRock(diamond, TiltNormal);
        var materials = new ShaderMaterial[SunMoon.Length, Classic.Length];
        for (int sun = 0; sun < SunMoon.Length; sun++)
        {
            for (int classic = 0; classic < Classic.Length; classic++)
            {
                materials[sun, classic] = MakeMaterial(shader,
                    SunMoon[sun], Classic[classic]);
            }
        }

        var directionMaterials = new[]
        {
            MakeMaterial(shader, 1.0f, 1.0f, ProceduralTerrainLab.DefaultLightDirection),
            MakeMaterial(shader, 1.0f, 1.0f,
                ProceduralTerrainLab.SunDirectionFromAngles(45, 35)),
            MakeMaterial(shader, 1.0f, 1.0f,
                ProceduralTerrainLab.SunDirectionFromAngles(225, 35)),
        };

        AddLabels(viewport);

        for (int i = 0; i < 10; i++)
        {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }

        using var batcher = new UltimaBatcher2D(host.GetCanvasItem());
        batcher.BeginFrame();
        batcher.Begin();
        for (int sun = 0; sun < SunMoon.Length; sun++)
        {
            for (int classic = 0; classic < Classic.Length; classic++)
            {
                int x = OriginX + classic * CellW + 24;
                int y = OriginY + sun * CellH + 34;
                batcher.AdoptLandMaterial(materials[sun, classic]);
                batcher.PushUiTransform(new Transform2D(
                    new Vector2(Zoom, 0), new Vector2(0, Zoom),
                    new Vector2(x, y)));
                batcher.DrawMeshLayer(layer);
                batcher.ClipEnd();
            }
        }

        for (int i = 0; i < directionMaterials.Length; i++)
        {
            int x = OriginX + i * CellW + 24;
            batcher.AdoptLandMaterial(directionMaterials[i]);
            batcher.PushUiTransform(new Transform2D(
                new Vector2(Zoom, 0), new Vector2(0, Zoom),
                new Vector2(x, SunDirectionY + 34)));
            batcher.DrawMeshLayer(tiltedLayer);
            batcher.ClipEnd();
        }
        batcher.End();

        await ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
        using Image image = Capture(viewport, Width, Height);
        LightingStats stats = Measure(image);

        Save(output, image, stats);
        GetTree().Quit(stats.Pass ? 0 : 1);
    }

    private static ShaderMaterial MakeMaterial(Shader shader, float sunMoon,
        float classic, Vector3? lightDirection = null)
    {
        var material = new ShaderMaterial { Shader = shader };
        material.SetShaderParameter("world_scale", ProceduralTerrainLab.DefaultWorldScale);
        material.SetShaderParameter("sprite_world_scale", ProceduralTerrainLab.SpriteWorldScale);
        material.SetShaderParameter("tile_space", true);
        material.SetShaderParameter("world_offset", Vector2.Zero);
        material.SetShaderParameter("light_direction",
            lightDirection ?? ProceduralTerrainLab.DefaultLightDirection);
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
        material.SetShaderParameter("sun_moon_brightness", sunMoon);
        material.SetShaderParameter("classic_light", classic);
        material.SetShaderParameter("forced_material", -1);
        material.SetShaderParameter("forced_stretched", false);
        material.SetShaderParameter("debug_materials", false);
        material.SetShaderParameter("debug_view", 0);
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

    private static MeshLayer BuildRock(Texture2D diamond, Vector3 normal)
    {
        var layer = new MeshLayer();
        layer.EnsureCapacity(1);
        layer.Count = 1;
        layer.WriteQuadAt(0, diamond,
            new GUO.Compat.Rectangle(AtlasX, AtlasY, Tile, Tile),
            0, 0, ShaderHueTranslator.GetHueVector(0), 0f);
        layer.Vertices[0].MaterialId = 5;
        layer.Vertices[0].NeighborMaterials = new Vector4(255f, 255f, 255f, 255f);
        layer.Vertices[0].TileX = 6;
        layer.Vertices[0].TileY = 4;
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
            "PROCEDURAL LAND LIGHTING - sun/moon rows x classic light columns, ROCK",
            16, 14, 760, 26, 17, new Color(0.92f, 0.94f, 0.86f, 0.95f));
        AddLabel(viewport, "mean luma must rise with either slider", 16, 36,
            520, 16, 11, new Color(0.74f, 0.80f, 0.72f, 0.85f));

        for (int classic = 0; classic < Classic.Length; classic++)
        {
            AddLabel(viewport, $"classic {Classic[classic]:0.0}",
                OriginX + classic * CellW + 24, OriginY - 12, 180, 18, 12,
                new Color(0.86f, 0.90f, 0.82f, 0.90f));
        }

        for (int sun = 0; sun < SunMoon.Length; sun++)
        {
            for (int classic = 0; classic < Classic.Length; classic++)
            {
                int x = OriginX + classic * CellW + 24;
                int y = OriginY + sun * CellH;
                AddLabel(viewport,
                    $"sunmoon {SunMoon[sun]:0.0} / classic {Classic[classic]:0.0}",
                    x, y, 210, 18, 11,
                    new Color(0.76f, 0.82f, 0.74f, 0.85f));
            }
        }

        AddLabel(viewport, "sun direction - tilted rock, sunmoon 1 / classic 1",
            OriginX + 24, SunDirectionY - 18, 520, 18, 12,
            new Color(0.86f, 0.90f, 0.82f, 0.90f));
        string[] directions = { "default", "az 45 / alt 35", "az 225 / alt 35" };
        for (int i = 0; i < directions.Length; i++)
        {
            AddLabel(viewport, directions[i],
                OriginX + i * CellW + 24, SunDirectionY, 210, 18, 11,
                new Color(0.76f, 0.82f, 0.74f, 0.85f));
        }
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

    private static LightingStats Measure(Image image)
    {
        var stats = new LightingStats
        {
            Luma = new float[SunMoon.Length, Classic.Length],
            DirectionLuma = new float[3],
            SunRises = true,
            ClassicRises = true,
            SunDirectionResponds = true,
            Drawn = false,
        };

        for (int sun = 0; sun < SunMoon.Length; sun++)
        {
            for (int classic = 0; classic < Classic.Length; classic++)
            {
                stats.Luma[sun, classic] = MeanLuma(image,
                    OriginX + classic * CellW + 24,
                    OriginY + sun * CellH + 34);
                if (stats.Luma[sun, classic] > 0.01f)
                {
                    stats.Drawn = true;
                }
            }
        }

        for (int i = 0; i < 3; i++)
        {
            stats.DirectionLuma[i] = MeanLuma(image,
                OriginX + i * CellW + 24, SunDirectionY + 34);
            if (stats.DirectionLuma[i] <= 0.01f)
            {
                stats.SunDirectionResponds = false;
            }
        }

        if (Math.Abs(stats.DirectionLuma[1] - stats.DirectionLuma[2]) < 0.01f ||
            Math.Abs(stats.DirectionLuma[0] - stats.DirectionLuma[2]) < 0.01f)
        {
            stats.SunDirectionResponds = false;
        }

        for (int classic = 0; classic < Classic.Length; classic++)
        {
            if (!(stats.Luma[0, classic] < stats.Luma[1, classic]
                && stats.Luma[1, classic] < stats.Luma[2, classic]))
            {
                stats.SunRises = false;
            }

            float low = stats.Luma[2, classic] - stats.Luma[1, classic];
            float high = stats.Luma[1, classic] - stats.Luma[0, classic];
            if (low < 0.01f || high < 0.01f)
            {
                stats.SunRises = false;
            }
        }

        for (int sun = 1; sun < SunMoon.Length; sun++)
        {
            if (!(stats.Luma[sun, 0] < stats.Luma[sun, 1]
                && stats.Luma[sun, 1] < stats.Luma[sun, 2]))
            {
                stats.ClassicRises = false;
            }

            if (stats.Luma[sun, 1] - stats.Luma[sun, 0] < 0.005f
                || stats.Luma[sun, 2] - stats.Luma[sun, 1] < 0.005f)
            {
                stats.ClassicRises = false;
            }
        }

        stats.Pass = stats.Drawn && stats.SunRises && stats.ClassicRises &&
            stats.SunDirectionResponds;
        return stats;
    }

    private static float MeanLuma(Image image, int tileX, int tileY)
    {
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

    private static void Save(string output, Image image, LightingStats stats)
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

        for (int sun = 0; sun < SunMoon.Length; sun++)
        {
            GD.Print($"[procedural-land-lighting] sunmoon {SunMoon[sun]:0.0} " +
                $"classic 0.5={stats.Luma[sun, 0]:0.000} " +
                $"1.0={stats.Luma[sun, 1]:0.000} " +
                $"1.5={stats.Luma[sun, 2]:0.000}");
        }

        GD.Print($"[procedural-land-lighting] sun direction " +
            $"default={stats.DirectionLuma[0]:0.000} " +
            $"45/35={stats.DirectionLuma[1]:0.000} " +
            $"225/35={stats.DirectionLuma[2]:0.000}");

        string line = $"[procedural-land-lighting] " +
            $"{(stats.Pass ? "PASS" : "FAIL")} path={output} " +
            $"size={Width}x{Height} drawn={stats.Drawn} " +
            $"sun_rises={stats.SunRises} classic_rises={stats.ClassicRises} " +
            $"sun_direction={stats.SunDirectionResponds} " +
            $"dir_luma={stats.DirectionLuma[0]:0.000}/" +
            $"{stats.DirectionLuma[1]:0.000}/{stats.DirectionLuma[2]:0.000}";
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
        GD.Print("[procedural-land-lighting] headless display cannot rasterize; " +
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
            GD.PrintErr($"[procedural-land-lighting] FAIL: capture child exited " +
                $"{exitCode} without writing {output}");
            GetTree().Quit(1);
            return;
        }

        using Image image = Image.LoadFromFile(output);
        if (image == null)
        {
            GD.PrintErr("[procedural-land-lighting] FAIL: could not load " + output);
            GetTree().Quit(1);
            return;
        }

        LightingStats stats = Measure(image);
        try
        {
            Save(output, image, stats);
        }
        catch (Exception ex)
        {
            GD.PrintErr("[procedural-land-lighting] FAIL: " + ex.Message);
            GetTree().Quit(1);
            return;
        }

        GetTree().Quit(stats.Pass ? 0 : 1);
    }

    private static string OutputPath()
    {
        string configured = System.Environment.GetEnvironmentVariable(
            "GUO_PROCEDURAL_LAND_LIGHTING_PROBE");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return Path.GetFullPath(configured);
        }

        string project = ProjectSettings.GlobalizePath("res://");
        return Path.GetFullPath(Path.Combine(project, "..", "..", "build",
            "procedural_land_lighting.png"));
    }

    private static float Luma(Color c) =>
        c.R * 0.299f + c.G * 0.587f + c.B * 0.114f;

    private struct LightingStats
    {
        public float[,] Luma;
        public float[] DirectionLuma;
        public bool Drawn;
        public bool SunRises;
        public bool ClassicRises;
        public bool SunDirectionResponds;
        public bool Pass;
    }
}
#endif
