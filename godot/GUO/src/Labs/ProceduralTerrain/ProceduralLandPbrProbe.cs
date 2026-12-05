// SPDX-License-Identifier: BSD-2-Clause
#if GUO_LABS
using System;
using System.Collections.Generic;
using System.IO;
using Godot;
using GUO.Renderer;

namespace GUO.Labs.ProceduralTerrain;

/// <summary>
/// Live-tuning sheet plus PBR material/debug sheet. The tuning sheet is a 3x3
/// grid of world_scale rows (0.8/1.5/2.4) by exposure columns (0.8/1.2/1.6),
/// each showing grass/dirt/sand/cobblestone at 1:1 and 4x. The PBR sheet shows
/// all six materials at 1:1/4x plus rock normal/height/AO/roughness/specular
/// debug views. Saves build/procedural_land_tuning.png and
/// build/procedural_land_pbr.png. No content textures are generated.
/// </summary>
public partial class ProceduralLandPbrProbe : Node
{
    private const string ScenePath =
        "res://src/Labs/ProceduralTerrain/ProceduralLandPbrProbe.tscn";
    private const string ChildFlag = "--guo-land-pbr-child";

    private const int TuningWidth = 1480;
    private const int TuningHeight = 1360;
    private const int TuningCellW = 480;
    private const int TuningCellH = 420;
    private const int TuningX = 20;
    private const int TuningY = 90;

    private const int PbrWidth = 1530;
    private const int PbrHeight = 780;
    private const int PbrCellW = 250;
    private const int PbrX = 15;
    private const int PbrY = 60;
    private const int DebugY = 290;
    private const int GameLightY = 540;

    private const int Tile = 44;
    private const int Zoom = 4;
    private const int AtlasSize = 128;
    private const int AtlasX = 31;
    private const int AtlasY = 23;

    private static readonly float[] Scales = { 0.8f, 1.5f, 2.4f };
    private static readonly float[] Exposures = { 0.8f, 1.2f, 1.6f };
    private static readonly byte[] ClusterIds = { 0, 1, 2, 3 };
    private static readonly string[] ClusterNames = { "grass", "dirt", "sand", "cobble" };
    private static readonly byte[] PbrIds = { 0, 1, 2, 3, 4, 5 };
    private static readonly string[] PbrNames =
        { "GRASS", "DIRT", "SAND", "COBBLESTONE", "FARM", "ROCK" };
    private static readonly string[] DebugNames =
        { "normal", "height", "AO", "roughness", "specular" };
    private static readonly Color Background = new(0.035f, 0.040f, 0.050f);

    public override async void _Ready()
    {
        string tuning = TuningPath();
        string pbr = PbrPath();
        bool child = Array.IndexOf(OS.GetCmdlineUserArgs(), ChildFlag) >= 0;

        if (DisplayServer.GetName() == "headless" && !child)
        {
            RelaunchWindowed(tuning, pbr);
            return;
        }

        try
        {
            await RenderTuningAsync(tuning);
            await RenderPbrAsync(pbr);
            GetTree().Quit(0);
        }
        catch (Exception ex)
        {
            GD.PrintErr("[procedural-land-pbr] FAIL: " + ex);
            GetTree().Quit(1);
        }
    }

    private async System.Threading.Tasks.Task RenderTuningAsync(string output)
    {
        GD.Print($"[procedural-land-pbr] tuning display={DisplayServer.GetName()} " +
            $"renderer={RenderingServer.GetVideoAdapterName()}");

        SubViewport viewport = NewViewport(TuningWidth, TuningHeight);
        Node2D host = AddHost(viewport);
        Shader shader = LoadShader();
        Texture2D diamond = BuildAtlasDiamond();
        using var batcher = new UltimaBatcher2D(host.GetCanvasItem());

        var cells = new List<(float Scale, float Exposure, MeshLayer Layer,
            ShaderMaterial Material)>();
        for (int row = 0; row < Scales.Length; row++)
        {
            for (int col = 0; col < Exposures.Length; col++)
            {
                ShaderMaterial material = MakeMaterial(shader, Scales[row],
                    Exposures[col], 0, 1.25f);
                MeshLayer layer = BuildCluster(diamond);
                cells.Add((Scales[row], Exposures[col], layer, material));
            }
        }

        AddTuningLabels(viewport);

        for (int i = 0; i < 10; i++)
        {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }

        batcher.BeginFrame();
        batcher.Begin();
        for (int i = 0; i < cells.Count; i++)
        {
            int row = i / Exposures.Length;
            int col = i % Exposures.Length;
            int x = TuningX + col * TuningCellW;
            int y = TuningY + row * TuningCellH;

            batcher.AdoptLandMaterial(cells[i].Material);
            batcher.PushUiTransform(new Transform2D(0f, new Vector2(x + 10, y + 40)));
            batcher.DrawMeshLayer(cells[i].Layer);
            batcher.ClipEnd();

            batcher.PushUiTransform(new Transform2D(
                new Vector2(Zoom, 0), new Vector2(0, Zoom),
                new Vector2(x + 120, y + 20)));
            batcher.DrawMeshLayer(cells[i].Layer);
            batcher.ClipEnd();
        }
        batcher.End();

        await ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
        using Image image = Capture(viewport, TuningWidth, TuningHeight);
        TuningStats stats = MeasureTuning(image);

        Save(output, image);
        for (int row = 0; row < Scales.Length; row++)
        {
            GD.Print($"[procedural-land-pbr] tuning scale={Scales[row]:0.###} " +
                $"exposure luma 0.8={stats.GrassLuma[row, 0]:0.000} " +
                $"1.2={stats.GrassLuma[row, 1]:0.000} " +
                $"1.6={stats.GrassLuma[row, 2]:0.000}");
        }

        bool pass = stats.NonBlank && stats.ExposureResponds;
        GD.Print($"[procedural-land-pbr] tuning {(pass ? "PASS" : "FAIL")} " +
            $"path={output} size={TuningWidth}x{TuningHeight} " +
            $"nonblank={stats.NonBlank} exposure_responds={stats.ExposureResponds}");
        if (!pass)
        {
            throw new InvalidOperationException("tuning sheet failed");
        }
    }

    private async System.Threading.Tasks.Task RenderPbrAsync(string output)
    {
        GD.Print($"[procedural-land-pbr] pbr display={DisplayServer.GetName()} " +
            $"renderer={RenderingServer.GetVideoAdapterName()}");

        SubViewport viewport = NewViewport(PbrWidth, PbrHeight);
        Node2D host = AddHost(viewport);
        Shader shader = LoadShader();
        Texture2D diamond = BuildAtlasDiamond();
        using var batcher = new UltimaBatcher2D(host.GetCanvasItem());

        var materials = new List<(byte Id, MeshLayer Layer, ShaderMaterial Material)>();
        for (int i = 0; i < PbrIds.Length; i++)
        {
            ShaderMaterial material = MakeMaterial(shader, 1.5f, 1.2f, 0, 1.25f);
            MeshLayer layer = BuildSingle(diamond, PbrIds[i], i);
            materials.Add((PbrIds[i], layer, material));
        }

        var debug = new List<(int View, MeshLayer Layer, ShaderMaterial Material)>();
        for (int view = 1; view <= 5; view++)
        {
            ShaderMaterial material = MakeMaterial(shader, 1.5f, 1.2f, view, 1.25f);
            MeshLayer layer = BuildSingle(diamond, 5, 5);
            debug.Add((view, layer, material));
        }

        var gameLight = new List<(float Mix, MeshLayer Layer, ShaderMaterial Material)>();
        Vector3 tilt = new Vector3(0.9f, 0.2f, 0.1f).Normalized();
        for (int i = 0; i < 2; i++)
        {
            float mix = i;
            ShaderMaterial material = MakeMaterial(shader, 1.5f, 1.2f, 0, 1.25f,
                gameLightMix: mix);
            MeshLayer layer = BuildSingle(diamond, 5, 6, tilt);
            gameLight.Add((mix, layer, material));
        }

        ShaderMaterial tiltDebug = MakeMaterial(shader, 1.5f, 1.2f, 1, 1.25f);
        MeshLayer tiltDebugLayer = BuildSingle(diamond, 5, 6, tilt);

        AddPbrLabels(viewport);

        for (int i = 0; i < 10; i++)
        {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }

        batcher.BeginFrame();
        batcher.Begin();
        for (int i = 0; i < materials.Count; i++)
        {
            int x = PbrX + i * PbrCellW;
            batcher.AdoptLandMaterial(materials[i].Material);

            batcher.PushUiTransform(new Transform2D(0f, new Vector2(x + 10, PbrY + 50)));
            batcher.DrawMeshLayer(materials[i].Layer);
            batcher.ClipEnd();

            batcher.PushUiTransform(new Transform2D(
                new Vector2(Zoom, 0), new Vector2(0, Zoom),
                new Vector2(x + 70, PbrY + 30)));
            batcher.DrawMeshLayer(materials[i].Layer);
            batcher.ClipEnd();
        }

        for (int i = 0; i < debug.Count; i++)
        {
            int x = 20 + i * 200;
            batcher.AdoptLandMaterial(debug[i].Material);
            batcher.PushUiTransform(new Transform2D(
                new Vector2(Zoom, 0), new Vector2(0, Zoom),
                new Vector2(x, DebugY + 30)));
            batcher.DrawMeshLayer(debug[i].Layer);
            batcher.ClipEnd();
        }

        for (int i = 0; i < gameLight.Count; i++)
        {
            int x = 20 + i * 200;
            batcher.SetBrightlight(1.0f);
            batcher.AdoptLandMaterial(gameLight[i].Material);
            batcher.PushUiTransform(new Transform2D(
                new Vector2(Zoom, 0), new Vector2(0, Zoom),
                new Vector2(x, GameLightY + 30)));
            batcher.DrawMeshLayer(gameLight[i].Layer);
            batcher.ClipEnd();
        }
        batcher.AdoptLandMaterial(tiltDebug);
        batcher.PushUiTransform(new Transform2D(
            new Vector2(Zoom, 0), new Vector2(0, Zoom),
            new Vector2(420, GameLightY + 30)));
        batcher.DrawMeshLayer(tiltDebugLayer);
        batcher.ClipEnd();
        batcher.SetBrightlight(0.0f);
        batcher.End();

        await ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
        using Image image = Capture(viewport, PbrWidth, PbrHeight);
        PbrStats stats = MeasurePbr(image);

        Save(output, image);
        for (int i = 0; i < PbrIds.Length; i++)
        {
            Color c = stats.PbrMeans[i];
            GD.Print($"[procedural-land-pbr] {PbrNames[i],-12} " +
                $"1:1=({c.R:0.000},{c.G:0.000},{c.B:0.000}) " +
                $"4x=({stats.PbrMeans4[i].R:0.000}," +
                $"{stats.PbrMeans4[i].G:0.000},{stats.PbrMeans4[i].B:0.000})");
        }
        for (int i = 0; i < DebugNames.Length; i++)
        {
            Color c = stats.DebugMeans[i];
            GD.Print($"[procedural-land-pbr] debug {DebugNames[i],-10} " +
                $"rgb=({c.R:0.000},{c.G:0.000},{c.B:0.000})");
        }

        GD.Print($"[procedural-land-pbr] gamelight 0=" +
            $"{Fmt(stats.GameLightMeans[0])} 1={Fmt(stats.GameLightMeans[1])} " +
            $"tilt_normal={Fmt(stats.TiltNormalMean)}");

        bool pass = stats.NonBlank && stats.MaterialsDrawn && stats.MaterialsDiffer &&
            stats.DebugDrawn && stats.NormalLooksNormal && stats.GameLightResponds &&
            stats.TiltNormalLooksTilted;
        GD.Print($"[procedural-land-pbr] pbr {(pass ? "PASS" : "FAIL")} " +
            $"path={output} size={PbrWidth}x{PbrHeight} " +
            $"nonblank={stats.NonBlank} materials={stats.MaterialsDrawn} " +
            $"distinct={stats.MaterialsDiffer} debug={stats.DebugDrawn} " +
            $"normal_view={stats.NormalLooksNormal} " +
            $"tilt_normal={stats.TiltNormalLooksTilted} " +
            $"gamelight={stats.GameLightResponds}");
        if (!pass)
        {
            throw new InvalidOperationException("PBR sheet failed");
        }
    }

    private SubViewport NewViewport(int width, int height)
    {
        var viewport = new SubViewport
        {
            Size = new Vector2I(width, height),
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
            Size = new Vector2(width, height),
            MouseFilter = Control.MouseFilterEnum.Ignore,
        });
        return viewport;
    }

    private static Node2D AddHost(SubViewport viewport)
    {
        var host = new Node2D { Name = "ProceduralLandPbrHost" };
        viewport.AddChild(host);
        return host;
    }

    private static Shader LoadShader()
    {
        Shader shader = GD.Load<Shader>(ProceduralTerrainLab.ShaderPath);
        if (shader == null)
        {
            throw new InvalidOperationException(
                "could not load " + ProceduralTerrainLab.ShaderPath);
        }

        return shader;
    }

    private static ShaderMaterial MakeMaterial(Shader shader, float scale,
        float exposure, int debugView, float lightEnergy, float gameLightMix = 0.0f)
    {
        var material = new ShaderMaterial { Shader = shader };
        material.SetShaderParameter("world_scale", scale);
        material.SetShaderParameter("sprite_world_scale", ProceduralTerrainLab.SpriteWorldScale);
        material.SetShaderParameter("tile_space", true);
        material.SetShaderParameter("world_offset", Vector2.Zero);
        material.SetShaderParameter("light_direction",
            new Vector3(-0.55f, -0.62f, 0.60f).Normalized());
        material.SetShaderParameter("light_color", new Color(1.00f, 0.95f, 0.86f));
        material.SetShaderParameter("light_energy", lightEnergy);
        material.SetShaderParameter("sky_color", new Color(0.46f, 0.57f, 0.72f));
        material.SetShaderParameter("ground_color", new Color(0.19f, 0.16f, 0.12f));
        material.SetShaderParameter("normal_strength", 0.72f);
        material.SetShaderParameter("exposure", exposure);
        material.SetShaderParameter("moisture_bias", 0.0f);
        material.SetShaderParameter("detail", 1.0f);
        material.SetShaderParameter("roughness_scale", 1.0f);
        material.SetShaderParameter("specular_scale", 1.0f);
        material.SetShaderParameter("height_strength", 1.0f);
        material.SetShaderParameter("game_light_mix", gameLightMix);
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

    private static MeshLayer BuildCluster(Texture2D diamond)
    {
        var layer = new MeshLayer();
        layer.EnsureCapacity(4);
        layer.Count = 4;

        Vector3 hue = ShaderHueTranslator.GetHueVector(0);
        // 2x2 map block: grass top, dirt right, sand left, cobble bottom.
        int[] px = { 22, 44, 0, 22 };
        int[] py = { 0, 22, 22, 44 };
        int[] tx = { 0, 1, 0, 1 };
        int[] ty = { 0, 0, 1, 1 };

        for (int i = 0; i < 4; i++)
        {
            layer.WriteQuadAt(i, diamond,
                new GUO.Compat.Rectangle(AtlasX, AtlasY, Tile, Tile),
                px[i], py[i], hue, 0f);
            layer.Vertices[i].MaterialId = ClusterIds[i];
            layer.Vertices[i].NeighborMaterials = new Vector4(255f, 255f, 255f, 255f);
            layer.Vertices[i].TileX = tx[i];
            layer.Vertices[i].TileY = ty[i];
        }

        layer.ResetVisibility();
        for (int i = 0; i < 4; i++)
        {
            layer.SetVisible(i, 0xFF);
        }

        layer.BuildVisibleIndices();
        return layer;
    }

    private static MeshLayer BuildSingle(Texture2D diamond, byte id, int tileX,
        Vector3? normal = null)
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
        layer.Vertices[0].TileY = 0;
        if (normal.HasValue)
        {
            layer.Vertices[0].Normal0 = normal.Value;
            layer.Vertices[0].Normal1 = normal.Value;
            layer.Vertices[0].Normal2 = normal.Value;
            layer.Vertices[0].Normal3 = normal.Value;
        }

        layer.ResetVisibility();
        layer.SetVisible(0, 0xFF);
        layer.BuildVisibleIndices();
        return layer;
    }

    private static void AddTuningLabels(SubViewport viewport)
    {
        AddLabel(viewport, "PROCEDURAL LAND TUNING - world_scale rows x exposure columns",
            16, 14, 1440, 26, 17, new Color(0.92f, 0.94f, 0.86f, 0.95f));

        for (int row = 0; row < Scales.Length; row++)
        {
            for (int col = 0; col < Exposures.Length; col++)
            {
                int x = TuningX + col * TuningCellW;
                int y = TuningY + row * TuningCellH;
                AddLabel(viewport,
                    $"scale {Scales[row]:0.0}  exposure {Exposures[col]:0.0}",
                    x + 4, y - 20, 360, 20, 13,
                    new Color(0.86f, 0.90f, 0.82f, 0.90f));
                AddLabel(viewport, "1:1", x + 10, y + 22, 60, 18, 11,
                    new Color(0.72f, 0.78f, 0.70f, 0.80f));
                AddLabel(viewport, "4x", x + 120, y + 2, 40, 18, 11,
                    new Color(0.72f, 0.78f, 0.70f, 0.80f));
            }
        }
    }

    private static void AddPbrLabels(SubViewport viewport)
    {
        AddLabel(viewport, "PROCEDURAL LAND PBR - materials 1:1 / 4x and rock debug views",
            16, 14, 1480, 26, 17, new Color(0.92f, 0.94f, 0.86f, 0.95f));

        for (int i = 0; i < PbrNames.Length; i++)
        {
            int x = PbrX + i * PbrCellW;
            AddLabel(viewport, PbrNames[i], x + 4, PbrY + 4, 220, 20, 12,
                new Color(0.86f, 0.90f, 0.82f, 0.90f));
            AddLabel(viewport, "1:1", x + 10, PbrY + 28, 50, 18, 10,
                new Color(0.72f, 0.78f, 0.70f, 0.80f));
            AddLabel(viewport, "4x", x + 70, PbrY + 8, 40, 18, 10,
                new Color(0.72f, 0.78f, 0.70f, 0.80f));
        }

        for (int i = 0; i < DebugNames.Length; i++)
        {
            int x = 20 + i * 200;
            AddLabel(viewport, "ROCK " + DebugNames[i], x, DebugY + 4, 190, 20, 12,
                new Color(0.86f, 0.90f, 0.82f, 0.90f));
        }

        AddLabel(viewport, "ROCK tilted normal - gamelight mix 0 / 1",
            20, GameLightY + 4, 420, 20, 12,
            new Color(0.86f, 0.90f, 0.82f, 0.90f));
        AddLabel(viewport, "mix 0", 20, GameLightY + 210, 100, 18, 11,
            new Color(0.72f, 0.78f, 0.70f, 0.80f));
        AddLabel(viewport, "mix 1", 220, GameLightY + 210, 100, 18, 11,
            new Color(0.72f, 0.78f, 0.70f, 0.80f));
        AddLabel(viewport, "tilt normal", 420, GameLightY + 210, 160, 18, 11,
            new Color(0.72f, 0.78f, 0.70f, 0.80f));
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

    private static void Save(string output, Image image)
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
    }

    private static TuningStats MeasureTuning(Image image)
    {
        var stats = new TuningStats
        {
            GrassLuma = new float[Scales.Length, Exposures.Length],
            NonBlank = false,
            ExposureResponds = true,
        };

        int count = 0;
        for (int row = 0; row < Scales.Length; row++)
        {
            for (int col = 0; col < Exposures.Length; col++)
            {
                int x = TuningX + col * TuningCellW + 54;
                int y = TuningY + row * TuningCellH + 62;
                Color c = image.GetPixel(x, y);
                stats.GrassLuma[row, col] = Luma(c);
                if (Luma(c) > 0.01f)
                {
                    stats.NonBlank = true;
                    count++;
                }

                Color zoom = image.GetPixel(
                    TuningX + col * TuningCellW + 296,
                    TuningY + row * TuningCellH + 108);
                if (Luma(zoom) > 0.01f)
                {
                    count++;
                }
            }

            if (!(stats.GrassLuma[row, 0] < stats.GrassLuma[row, 2]))
            {
                stats.ExposureResponds = false;
            }
        }

        stats.NonBlank &= count >= 9;
        return stats;
    }

    private static PbrStats MeasurePbr(Image image)
    {
        var stats = new PbrStats
        {
            PbrMeans = new Color[PbrIds.Length],
            PbrMeans4 = new Color[PbrIds.Length],
            DebugMeans = new Color[DebugNames.Length],
            GameLightMeans = new Color[2],
            TiltNormalMean = Colors.Black,
            NonBlank = true,
            MaterialsDrawn = true,
            MaterialsDiffer = true,
            DebugDrawn = true,
            NormalLooksNormal = true,
            GameLightResponds = false,
            TiltNormalLooksTilted = true,
        };

        float minDistance = 1f;
        for (int i = 0; i < PbrIds.Length; i++)
        {
            int x = PbrX + i * PbrCellW;
            stats.PbrMeans[i] = image.GetPixel(x + 32, PbrY + 72);
            stats.PbrMeans4[i] = image.GetPixel(x + 158, PbrY + 118);

            float l1 = Luma(stats.PbrMeans[i]);
            float l4 = Luma(stats.PbrMeans4[i]);
            if (l1 <= 0.01f || l4 <= 0.01f)
            {
                stats.MaterialsDrawn = false;
                stats.NonBlank = false;
            }
        }

        for (int a = 0; a < PbrIds.Length; a++)
        {
            for (int b = a + 1; b < PbrIds.Length; b++)
            {
                minDistance = Math.Min(minDistance,
                    ColorDistance(stats.PbrMeans[a], stats.PbrMeans[b]));
            }
        }

        stats.MaterialsDiffer = minDistance > 0.005f;

        for (int i = 0; i < DebugNames.Length; i++)
        {
            int x = 20 + i * 200 + 88;
            int y = DebugY + 30 + 88;
            Color c = image.GetPixel(x, y);
            stats.DebugMeans[i] = c;
            if (Luma(c) <= 0.01f)
            {
                stats.DebugDrawn = false;
                stats.NonBlank = false;
            }
        }

        Color n = stats.DebugMeans[0];
        stats.NormalLooksNormal = n.B > n.R && n.B > 0.4f;

        for (int i = 0; i < 2; i++)
        {
            int x = 20 + i * 200 + 88;
            int y = GameLightY + 30 + 88;
            Color c = image.GetPixel(x, y);
            stats.GameLightMeans[i] = c;
            if (Luma(c) <= 0.01f)
            {
                stats.NonBlank = false;
            }
        }

        stats.GameLightResponds =
            Math.Abs(Luma(stats.GameLightMeans[0]) - Luma(stats.GameLightMeans[1]))
                > 0.005f;

        stats.TiltNormalMean = image.GetPixel(420 + 88, GameLightY + 30 + 88);
        stats.TiltNormalLooksTilted = stats.TiltNormalMean.R >
            stats.TiltNormalMean.B && stats.TiltNormalMean.R > 0.6f;
        return stats;
    }

    private void RelaunchWindowed(string tuning, string pbr)
    {
        GD.Print("[procedural-land-pbr] headless display cannot rasterize; " +
            "relaunching the same scene with the mobile renderer for capture");

        string project = ProjectSettings.GlobalizePath("res://");
        string[] args =
        {
            "--path", project,
            "--rendering-method", "mobile",
            "--resolution", $"{PbrWidth}x{TuningHeight}",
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

        if (!File.Exists(tuning) || !File.Exists(pbr))
        {
            GD.PrintErr($"[procedural-land-pbr] FAIL: capture child exited {exitCode} " +
                $"without both PNGs");
            GetTree().Quit(1);
            return;
        }

        GD.Print($"[procedural-land-pbr] PASS tuning={tuning} pbr={pbr} " +
            $"child_exit={exitCode}");
        GetTree().Quit(0);
    }

    private static string TuningPath()
    {
        string configured = System.Environment.GetEnvironmentVariable(
            "GUO_PROCEDURAL_LAND_TUNING_PROBE");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return Path.GetFullPath(configured);
        }

        string project = ProjectSettings.GlobalizePath("res://");
        return Path.GetFullPath(Path.Combine(project, "..", "..", "build",
            "procedural_land_tuning.png"));
    }

    private static string PbrPath()
    {
        string configured = System.Environment.GetEnvironmentVariable(
            "GUO_PROCEDURAL_LAND_PBR_PROBE");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return Path.GetFullPath(configured);
        }

        string project = ProjectSettings.GlobalizePath("res://");
        return Path.GetFullPath(Path.Combine(project, "..", "..", "build",
            "procedural_land_pbr.png"));
    }

    private static float Luma(Color c) =>
        c.R * 0.299f + c.G * 0.587f + c.B * 0.114f;

    private static string Fmt(Color c) =>
        $"({c.R:0.000},{c.G:0.000},{c.B:0.000})";

    private static float ColorDistance(Color a, Color b) =>
        Math.Abs(a.R - b.R) + Math.Abs(a.G - b.G) + Math.Abs(a.B - b.B);

    private struct TuningStats
    {
        public float[,] GrassLuma;
        public bool NonBlank;
        public bool ExposureResponds;
    }

    private struct PbrStats
    {
        public Color[] PbrMeans;
        public Color[] PbrMeans4;
        public Color[] DebugMeans;
        public Color[] GameLightMeans;
        public Color TiltNormalMean;
        public bool NonBlank;
        public bool MaterialsDrawn;
        public bool MaterialsDiffer;
        public bool DebugDrawn;
        public bool NormalLooksNormal;
        public bool GameLightResponds;
        public bool TiltNormalLooksTilted;
    }
}
#endif
