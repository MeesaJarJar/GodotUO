// SPDX-License-Identifier: BSD-2-Clause
#if GUO_LABS
using System;
using System.IO;
using Godot;
using GUO.Renderer;

namespace GUO.Labs.ProceduralTerrain;

/// <summary>
/// Readability proof at the real UO land-tile size: a 44x44 diamond drawn
/// 1:1 and a second one at 4x camera zoom for each of grass, dirt, sand and
/// cobblestone. Both use the loose-flat path (a canvas rect under a
/// per-class procedural material), so this also proves the forced_material
/// branch without CUSTOM0. Saves build/procedural_land_44px.png.
/// </summary>
public partial class ProceduralLand44Probe : Node
{
    private const string ScenePath =
        "res://src/Labs/ProceduralTerrain/ProceduralLand44Probe.tscn";
    private const string ChildFlag = "--guo-land-44-child";

    private const int Width = 560;
    private const int Height = 880;
    private const int Tile = 44;
    private const int Zoom = 4;
    private const int RowHeight = 192;
    private const int FirstRowY = 80;
    private const int NativeX = 70;
    private const int ZoomX = 290;
    private const int NativeStride = 48;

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
            GD.PrintErr("[procedural-land-44] FAIL: " + ex);
            GetTree().Quit(1);
        }
    }

    private async System.Threading.Tasks.Task RenderAsync(string output)
    {
        GD.Print($"[procedural-land-44] display={DisplayServer.GetName()} " +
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

        var host = new Node2D { Name = "ProceduralLand44Host" };
        viewport.AddChild(host);

        // The loose-flat path's real materials: MaterialFor returns the
        // per-class material created by the lab (forced_material, no CUSTOM0).
        ProceduralTerrainLab.Enable(null);
        var materials = new ShaderMaterial[MaterialIds.Length];
        ushort[] graphics = { 0x0003, 0x0071, 0x0016, 0x022C };
        for (int i = 0; i < MaterialIds.Length; i++)
        {
            if (ProceduralLandMaterials.Classify(graphics[i]) != MaterialIds[i])
            {
                throw new InvalidOperationException(
                    $"graphic {graphics[i]:X4} does not classify to {MaterialIds[i]}");
            }

            materials[i] = ProceduralTerrainLab.MaterialFor(graphics[i]);
            if (materials[i] == null)
            {
                throw new InvalidOperationException(
                    $"MaterialFor({graphics[i]:X4}) returned null");
            }
        }

        using var batcher = new UltimaBatcher2D(host.GetCanvasItem());
        Texture2D diamond = BuildDiamond();
        Vector3 hue = ShaderHueTranslator.GetHueVector(0);
        var source = new GUO.Compat.Rectangle(0, 0, Tile, Tile);

        AddLabels(viewport);

        for (int i = 0; i < 10; i++)
        {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }

        batcher.BeginFrame();
        batcher.Begin();

        // 1:1: one 44 px tile, the size the client draws at zoom 1.
        for (int i = 0; i < MaterialIds.Length; i++)
        {
            batcher.DrawLand(diamond,
                new Vector2(NativeX, NativeY(i)), source, hue, 0f, Vector2.Zero,
                Vector2.One, SpriteEffects.None, 0f, materials[i]);
        }

        // 4x: the same 44 px geometry under a camera-scale item, which is what
        // the game's zoom does (VERTEX stays in map pixels).
        batcher.PushUiTransform(new Transform2D(
            new Vector2(Zoom, 0), new Vector2(0, Zoom),
            new Vector2(ZoomX, FirstRowY)));
        for (int i = 0; i < MaterialIds.Length; i++)
        {
            batcher.DrawLand(diamond,
                new Vector2(0, i * NativeStride), source, hue, 0f, Vector2.Zero,
                Vector2.One, SpriteEffects.None, 0f, materials[i]);
        }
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
        // The probe process exits now; the batcher's items still reference the
        // lab materials, so leave their disposal to process teardown.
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
                image.SetPixel(x, y, d <= half ? Colors.White : new Color(1f, 1f, 1f, 0f));
            }
        }

        return ImageTexture.CreateFromImage(image);
    }

    private static int NativeY(int row) => FirstRowY + row * RowHeight + 66;

    private static void AddLabels(SubViewport viewport)
    {
        AddLabel(viewport, "PROCEDURAL LAND 44 px  -  1:1 and 4x zoom",
            16, 12, 520, 26, 17, new Color(0.92f, 0.94f, 0.86f, 0.95f));
        AddLabel(viewport, "1:1 (44 px)", NativeX, 48, 150, 22, 14,
            new Color(0.82f, 0.88f, 0.78f));
        AddLabel(viewport, "4x zoom (176 px)", ZoomX, 48, 190, 22, 14,
            new Color(0.82f, 0.88f, 0.78f));

        for (int i = 0; i < MaterialIds.Length; i++)
        {
            AddLabel(viewport, $"{MaterialNames[i]} id {MaterialIds[i]}",
                NativeX - 8, NativeY(i) + Tile + 4, 160, 20, 13,
                new Color(0.86f, 0.90f, 0.82f, 0.90f));
            AddLabel(viewport, "4x",
                ZoomX + 72, FirstRowY + i * RowHeight + Tile * Zoom + 4, 60, 18, 12,
                new Color(0.72f, 0.78f, 0.70f, 0.75f));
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

        for (int i = 0; i < MaterialIds.Length; i++)
        {
            Color n = stats.NativeMeans[i];
            Color z = stats.ZoomMeans[i];
            GD.Print($"[procedural-land-44]   {i} {MaterialNames[i],-12} " +
                $"1:1 rgb=({n.R:0.000},{n.G:0.000},{n.B:0.000})  " +
                $"4x rgb=({z.R:0.000},{z.G:0.000},{z.B:0.000})");
        }

        bool pass = stats.CornersClear && stats.CentersDrawn && stats.MinDistance >= 0.02f;
        string line = $"[procedural-land-44] {(pass ? "PASS" : "FAIL")} path={output} " +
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
            throw new InvalidOperationException("44 px probe image did not prove readability");
        }
    }

    private static Stats Measure(Image image)
    {
        var stats = new Stats
        {
            NativeMeans = new Color[MaterialIds.Length],
            ZoomMeans = new Color[MaterialIds.Length],
            CornersClear = true,
            CentersDrawn = true,
            MinDistance = 1f,
        };

        for (int i = 0; i < MaterialIds.Length; i++)
        {
            int nativeX = NativeX;
            int nativeY = NativeY(i);
            int zoomX = ZoomX;
            int zoomY = FirstRowY + i * RowHeight;

            Color nCorner = image.GetPixel(nativeX + 3, nativeY + 3);
            Color zCorner = image.GetPixel(zoomX + 4, zoomY + 4);
            stats.CornersClear &= IsBackground(nCorner) && IsBackground(zCorner);

            Color nCenter = image.GetPixel(nativeX + Tile / 2, nativeY + Tile / 2);
            Color zCenter = image.GetPixel(zoomX + Tile * Zoom / 2,
                zoomY + Tile * Zoom / 2);
            stats.CentersDrawn &= IsDrawn(nCenter) && IsDrawn(zCenter);

            stats.NativeMeans[i] = MeanDiamond(image, nativeX, nativeY, Tile, 1);
            stats.ZoomMeans[i] = MeanDiamond(image, zoomX, zoomY, Tile, Zoom);
        }

        for (int a = 0; a < MaterialIds.Length; a++)
        {
            for (int b = a + 1; b < MaterialIds.Length; b++)
            {
                stats.MinDistance = Math.Min(stats.MinDistance,
                    ColorDistance(stats.NativeMeans[a], stats.NativeMeans[b]));
            }
        }

        return stats;
    }

    private static Color MeanDiamond(Image image, int originX, int originY,
        int tile, int scale)
    {
        double r = 0, g = 0, b = 0;
        int n = 0;
        float half = tile * 0.5f;

        for (int y = 0; y < tile; y += 2)
        {
            for (int x = 0; x < tile; x += 2)
            {
                if (Math.Abs(x + 0.5f - half) + Math.Abs(y + 0.5f - half)
                    > tile * 0.30f)
                {
                    continue;
                }

                Color c = image.GetPixel(originX + x * scale + scale / 2,
                    originY + y * scale + scale / 2);
                r += c.R;
                g += c.G;
                b += c.B;
                n++;
            }
        }

        return n == 0
            ? Colors.Black
            : new Color((float)(r / n), (float)(g / n), (float)(b / n));
    }

    private static bool IsBackground(Color c) =>
        Math.Abs(c.R - Background.R) < 0.02f &&
        Math.Abs(c.G - Background.G) < 0.02f &&
        Math.Abs(c.B - Background.B) < 0.02f;

    private static bool IsDrawn(Color c) => ColorDistance(c, Background) > 0.05f;

    private static float ColorDistance(Color a, Color b) =>
        Math.Abs(a.R - b.R) + Math.Abs(a.G - b.G) + Math.Abs(a.B - b.B);

    private void RelaunchWindowed(string output)
    {
        GD.Print("[procedural-land-44] headless display cannot rasterize; " +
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
            GD.PrintErr($"[procedural-land-44] FAIL: capture child exited {exitCode} " +
                $"without writing {output}");
            GetTree().Quit(1);
            return;
        }

        using Image image = Image.LoadFromFile(output);
        if (image == null)
        {
            GD.PrintErr("[procedural-land-44] FAIL: could not load " + output);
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
            GD.PrintErr("[procedural-land-44] FAIL: " + ex.Message);
            GetTree().Quit(1);
            return;
        }

        GetTree().Quit(0);
    }

    private static string OutputPath()
    {
        string configured = System.Environment.GetEnvironmentVariable(
            "GUO_PROCEDURAL_LAND_44_PROBE");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return Path.GetFullPath(configured);
        }

        string project = ProjectSettings.GlobalizePath("res://");
        return Path.GetFullPath(Path.Combine(project, "..", "..", "build",
            "procedural_land_44px.png"));
    }

    private struct Stats
    {
        public Color[] NativeMeans;
        public Color[] ZoomMeans;
        public bool CornersClear;
        public bool CentersDrawn;
        public float MinDistance;
    }
}
#endif
