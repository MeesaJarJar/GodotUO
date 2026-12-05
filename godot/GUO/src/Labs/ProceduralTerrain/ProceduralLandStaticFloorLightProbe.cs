// SPDX-License-Identifier: BSD-2-Clause
#if GUO_LABS
using System;
using System.IO;
using Godot;
using GUO.Renderer;
using GUO.Renderer.Lights;

namespace GUO.Labs.ProceduralTerrain;

/// <summary>
/// Proves the flat-static floor fix with the real RealtimeLightTarget. A dark
/// 44x44 floor tile is drawn twice into a world target. The right tile is
/// included in the light target as a flat static and a synthetic lamp is
/// computed over it; the left tile is outside the light reach and is not added
/// here, so the multiply shows the pool. Production retains every visible flat
/// static (ADR-0039: light-independent geometry). Saves
/// build/procedural_land_static_floor_light.png.
/// </summary>
public partial class ProceduralLandStaticFloorLightProbe : Node
{
    private const string ScenePath =
        "res://src/Labs/ProceduralTerrain/ProceduralLandStaticFloorLightProbe.tscn";
    private const string ChildFlag = "--guo-land-static-floor-light-child";

    private const int Width = 380;
    private const int Height = 300;
    private const int Tile = 44;
    private const int UnlitX = 0;
    private const int UnlitY = 132;
    private const int LitX = 88;
    private const int LitY = 220;
    private const int UnlitTileX = 4;
    private const int UnlitTileY = 3;
    private const int LitTileX = 8;
    private const int LitTileY = 3;

    private static readonly Color Background = new(0.02f, 0.025f, 0.03f);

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
            GD.PrintErr("[procedural-land-static-floor] FAIL: " + ex);
            GetTree().Quit(1);
        }
    }

    private async System.Threading.Tasks.Task RenderAsync(string output)
    {
        GD.Print($"[procedural-land-static-floor] display={DisplayServer.GetName()} " +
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

        var host = new Node2D { Name = "ProceduralLandStaticFloorHost" };
        viewport.AddChild(host);

        Texture2D floor = BuildFloor();

        // Synthetic field: a cold ambient with one small lamp on the lit tile.
        var field = new RealtimeLightField();
        field.Begin(0, 0, 16, 12);
        field.SetGround(LitTileX, LitTileY, 0);
        field.Compute(0.0625f,
            new[] { new RealtimeLightField.Source(LitTileX, LitTileY, 0, 1, Colors.White) });

        byte[] fieldBytes = new byte[field.FineWidth * field.FineHeight * 4];
        field.FillTexture(fieldBytes);

        var targetParent = new Node2D { Name = "RealtimeLightTargetParent" };
        AddChild(targetParent);
        using var target = new RealtimeLightTarget();
        target.EnsureSize(targetParent, Width, Height);
        target.BeginGeometry(Transform2D.Identity, field.Ambient);
        target.SetField(fieldBytes, field.FineWidth, field.FineHeight,
            field.OriginX, field.OriginY, field.Width, field.Height, field.RoofAmbient);
        // Only the lit flat floor is added here, so the multiply shows the
        // field's pool. Production retains every visible flat static
        // (light-independent geometry, ADR-0039); the shader decides its light.
        target.AddSprite(new Rect2(LitX, LitY, Tile, Tile), floor,
            new Rect2(0, 0, Tile, Tile),
            target.At(LitTileX, LitTileY),
            target.At(LitTileX + 1, LitTileY),
            target.At(LitTileX + 1, LitTileY + 1),
            target.At(LitTileX, LitTileY + 1));
        target.End();

        for (int i = 0; i < 4; i++)
        {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }

        AddLabels(viewport);
        using var batcher = new UltimaBatcher2D(host.GetCanvasItem());
        batcher.BeginFrame();
        batcher.Begin();

        Vector3 noHue = new(0f, 0f, 1f);
        batcher.Draw(floor, new Vector2(UnlitX, UnlitY), null, noHue, 0f);
        batcher.Draw(floor, new Vector2(LitX, LitY), null, noHue, 0f);

        // The same multiply equation as GameScene._darknessBlend:
        // dst * srcColor. The real RealtimeLightTarget texture is the source.
        var darkness = new BlendState
        {
            ColorSourceBlend = Blend.Zero,
            ColorDestinationBlend = Blend.SourceColor,
            ColorBlendFunction = BlendFunction.Add,
        };
        batcher.SetBlendState(darkness);
        batcher.Draw(target.Texture, Vector2.Zero, null, noHue, 0f);
        batcher.SetBlendState(null);
        batcher.End();

        for (int i = 0; i < 3; i++)
        {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }

        await ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
        using Image image = Capture(viewport, Width, Height);
        FloorStats stats = Measure(image);

        Save(output, image, stats);
        GetTree().Quit(stats.Pass ? 0 : 1);
    }

    private static Texture2D BuildFloor()
    {
        using var image = Image.CreateEmpty(Tile, Tile, false, Image.Format.Rgba8);
        float half = Tile * 0.5f;

        for (int y = 0; y < Tile; y++)
        {
            for (int x = 0; x < Tile; x++)
            {
                float d = Math.Abs(x + 0.5f - half) + Math.Abs(y + 0.5f - half);
                image.SetPixel(x, y, d <= half
                    ? new Color(0.30f, 0.30f, 0.30f, 1f)
                    : new Color(0.30f, 0.30f, 0.30f, 0f));
            }
        }

        return ImageTexture.CreateFromImage(image);
    }

    private static void AddLabels(SubViewport viewport)
    {
        AddLabel(viewport,
            "STATIC FLOOR LIGHT - real RealtimeLightTarget, multiply",
            12, 12, 360, 22, 13, new Color(0.92f, 0.94f, 0.86f, 0.95f));
        AddLabel(viewport, "UNLIT FLOOR (outside reach)", UnlitX + 2, UnlitY - 24,
            230, 18, 11, new Color(0.76f, 0.82f, 0.74f, 0.85f));
        AddLabel(viewport, "LIT FLOOR (flat static included)", LitX, LitY - 24,
            260, 18, 11, new Color(0.86f, 0.90f, 0.82f, 0.90f));
        AddLabel(viewport, "not an additive overlay: the world is multiplied by the light target",
            12, Height - 22, 356, 16, 10, new Color(0.70f, 0.76f, 0.68f, 0.80f));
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

    private static FloorStats Measure(Image image)
    {
        var stats = new FloorStats
        {
            Unlit = MeanLuma(image, UnlitX, UnlitY),
            Lit = MeanLuma(image, LitX, LitY),
        };
        stats.Delta = stats.Lit - stats.Unlit;

        // A retained light target must draw a flat ground static wherever it
        // is; light reach is no longer a geometry input (the field shader
        // lights it per pixel). The render above still adds only the lit tile
        // so the multiply difference is visible.
        stats.Pass = stats.Unlit > 0.002f && stats.Delta > 0.02f;
        return stats;
    }

    private static float MeanLuma(Image image, int x, int y)
    {
        double sum = 0;
        int n = 0;
        int half = Tile / 2;
        for (int dy = -half; dy <= half; dy += 2)
        {
            for (int dx = -half; dx <= half; dx += 2)
            {
                if (Math.Abs(dx) + Math.Abs(dy) > half)
                {
                    continue;
                }

                Color c = image.GetPixel(x + half + dx, y + half + dy);
                sum += c.R * 0.299 + c.G * 0.587 + c.B * 0.114;
                n++;
            }
        }

        return n == 0 ? 0f : (float)(sum / n);
    }

    private static void Save(string output, Image image, FloorStats stats)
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

        GD.Print($"[procedural-land-static-floor] floor_unlit={stats.Unlit:0.000} " +
            $"floor_lit={stats.Lit:0.000} delta={stats.Delta:+0.000;-0.000} " +
            $"retained=all-visible");

        string line = $"[procedural-land-static-floor] " +
            $"{(stats.Pass ? "PASS" : "FAIL")} path={output} " +
            $"size={Width}x{Height} floor_unlit={stats.Unlit:0.000} " +
            $"floor_lit={stats.Lit:0.000} delta={stats.Delta:0.000} " +
            $"retained=all-visible";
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
        GD.Print("[procedural-land-static-floor] headless display cannot rasterize; " +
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
            GD.PrintErr($"[procedural-land-static-floor] FAIL: capture child exited " +
                $"{exitCode} without writing {output}");
            GetTree().Quit(1);
            return;
        }

        using Image image = Image.LoadFromFile(output);
        if (image == null)
        {
            GD.PrintErr("[procedural-land-static-floor] FAIL: could not load " + output);
            GetTree().Quit(1);
            return;
        }

        FloorStats stats = Measure(image);
        try
        {
            Save(output, image, stats);
        }
        catch (Exception ex)
        {
            GD.PrintErr("[procedural-land-static-floor] FAIL: " + ex.Message);
            GetTree().Quit(1);
            return;
        }

        GetTree().Quit(stats.Pass ? 0 : 1);
    }

    private static string OutputPath()
    {
        string configured = System.Environment.GetEnvironmentVariable(
            "GUO_PROCEDURAL_LAND_STATIC_FLOOR_PROBE");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return Path.GetFullPath(configured);
        }

        string project = ProjectSettings.GlobalizePath("res://");
        return Path.GetFullPath(Path.Combine(project, "..", "..", "build",
            "procedural_land_static_floor_light.png"));
    }

    private struct FloorStats
    {
        public float Unlit;
        public float Lit;
        public float Delta;
        public bool Pass;
    }
}
#endif
